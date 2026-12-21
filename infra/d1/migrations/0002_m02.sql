-- M02: synthetic import only; the application accepts named fixtures, never arbitrary source data.
CREATE TABLE IF NOT EXISTS sources (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), key TEXT NOT NULL,
  reference TEXT NOT NULL, type TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('confirmed','suggested','unverified','conflicted')),
  checked_at TEXT, url TEXT, UNIQUE(trip_id,key), UNIQUE(trip_id,id)
);
CREATE INDEX IF NOT EXISTS sources_by_trip ON sources(trip_id,key);
CREATE TABLE IF NOT EXISTS reservations (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), key TEXT NOT NULL, title TEXT NOT NULL,
  category TEXT NOT NULL, reference TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('confirmed','optional','unverified','conflicted')),
  source_id TEXT NOT NULL, source_reference TEXT NOT NULL, starts_at_utc TEXT, ends_at_utc TEXT, time_zone TEXT,
  UNIQUE(trip_id,key), UNIQUE(trip_id,id), FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id),
  CHECK((starts_at_utc IS NULL AND ends_at_utc IS NULL) OR (starts_at_utc IS NOT NULL AND time_zone IS NOT NULL AND (ends_at_utc IS NULL OR ends_at_utc>=starts_at_utc)))
);
CREATE INDEX IF NOT EXISTS reservations_by_trip ON reservations(trip_id,key);
CREATE TABLE IF NOT EXISTS itinerary_entries (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), key TEXT NOT NULL, title TEXT NOT NULL,
  kind TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('confirmed','optional','unverified','conflicted')),
  source_id TEXT NOT NULL, source_reference TEXT NOT NULL, reservation_id TEXT, local_date TEXT, starts_at_utc TEXT,
  ends_at_utc TEXT, time_zone TEXT, date_only INTEGER NOT NULL CHECK(date_only IN (0,1)), position INTEGER NOT NULL,
  UNIQUE(trip_id,key), UNIQUE(trip_id,id), FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id),
  FOREIGN KEY(trip_id,reservation_id) REFERENCES reservations(trip_id,id),
  CHECK((date_only=1 AND local_date IS NOT NULL AND starts_at_utc IS NULL AND ends_at_utc IS NULL) OR
        (date_only=0 AND starts_at_utc IS NOT NULL AND time_zone IS NOT NULL AND (ends_at_utc IS NULL OR ends_at_utc>=starts_at_utc)))
);
CREATE INDEX IF NOT EXISTS itinerary_by_trip ON itinerary_entries(trip_id,position);
CREATE TABLE IF NOT EXISTS travel_documents (
  id TEXT NOT NULL UNIQUE, trip_id TEXT NOT NULL, key TEXT NOT NULL, source_id TEXT NOT NULL, source_reference TEXT NOT NULL,
  title TEXT NOT NULL, media_type TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('confirmed','optional','unverified','conflicted')),
  PRIMARY KEY(trip_id,key), FOREIGN KEY(trip_id,key) REFERENCES documents(trip_id,key),
  FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id)
);
CREATE TABLE IF NOT EXISTS conflicts (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), target_type TEXT NOT NULL CHECK(target_type='reservation'),
  target_id TEXT NOT NULL, source_id TEXT NOT NULL, other_source_id TEXT NOT NULL, detail TEXT NOT NULL,
  UNIQUE(trip_id,target_id,source_id,other_source_id), CHECK(source_id<>other_source_id),
  FOREIGN KEY(trip_id,target_id) REFERENCES reservations(trip_id,id),
  FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id),
  FOREIGN KEY(trip_id,other_source_id) REFERENCES sources(trip_id,id)
);
CREATE INDEX IF NOT EXISTS conflicts_by_trip ON conflicts(trip_id,target_id);
CREATE TABLE IF NOT EXISTS transportation_legs (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), key TEXT NOT NULL, title TEXT NOT NULL,
  source_id TEXT NOT NULL, source_reference TEXT NOT NULL, reservation_id TEXT, origin TEXT NOT NULL, destination TEXT NOT NULL,
  starts_at_utc TEXT NOT NULL, ends_at_utc TEXT NOT NULL, time_zone TEXT NOT NULL, buffer_minutes INTEGER NOT NULL CHECK(buffer_minutes>=0),
  required_buffer_minutes INTEGER NOT NULL CHECK(required_buffer_minutes>=0), status TEXT NOT NULL CHECK(status IN ('confirmed','optional','unverified','conflicted')),
  UNIQUE(trip_id,key), FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id),
  FOREIGN KEY(trip_id,reservation_id) REFERENCES reservations(trip_id,id), CHECK(ends_at_utc>=starts_at_utc)
);
CREATE TABLE IF NOT EXISTS travel_readiness (
  trip_id TEXT PRIMARY KEY REFERENCES trips(id), display_time_zone TEXT NOT NULL, dietary_requirement TEXT NOT NULL,
  suitable_options TEXT NOT NULL CHECK(json_valid(suitable_options) AND json_type(suitable_options)='array'),
  entry_requirement TEXT NOT NULL, entry_status TEXT NOT NULL CHECK(entry_status IN ('confirmed','optional','unverified','conflicted')),
  source_id TEXT, source_reference TEXT, source_url TEXT, checked_at TEXT,
  FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id),
  CHECK((source_id IS NULL AND source_reference IS NULL AND source_url IS NULL AND checked_at IS NULL AND entry_status='unverified') OR
        (source_id IS NOT NULL AND source_reference IS NOT NULL AND source_url IS NOT NULL AND checked_at IS NOT NULL))
);
CREATE TABLE IF NOT EXISTS trip_imports (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), fixture TEXT NOT NULL CHECK(fixture='SG-TEST'),
  actor_id TEXT NOT NULL REFERENCES users(id), created_at TEXT NOT NULL, runs INTEGER NOT NULL CHECK(runs>=1),
  payload TEXT NOT NULL CHECK(json_valid(payload)), UNIQUE(trip_id,fixture)
);
CREATE INDEX IF NOT EXISTS imports_by_trip ON trip_imports(trip_id,fixture);
-- D1's gateway accepts one statement. The outer INSERT plus this trigger commits or rolls back together.
CREATE TRIGGER IF NOT EXISTS m02_import AFTER INSERT ON trip_imports
BEGIN
  SELECT CASE WHEN EXISTS(SELECT 1 FROM trip_members WHERE trip_id=NEW.trip_id AND user_id=NEW.actor_id AND role='owner')
    THEN 1 ELSE RAISE(ABORT,'import owner required') END;
  SELECT CASE WHEN json_type(NEW.payload,'$.sources')='array' AND json_type(NEW.payload,'$.reservations')='array'
    AND json_type(NEW.payload,'$.itinerary')='array' AND json_type(NEW.payload,'$.documents')='array'
    AND json_type(NEW.payload,'$.conflicts')='array' AND json_type(NEW.payload,'$.transportation')='array'
    AND json_type(NEW.payload,'$.readiness')='object' THEN 1 ELSE RAISE(ABORT,'malformed synthetic fixture') END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM json_each(NEW.payload,'$.sources') WHERE json_type(value,'$.id') IS NOT 'text' OR
    json_type(value,'$.key') IS NOT 'text' OR json_type(value,'$.reference') IS NOT 'text' OR json_type(value,'$.status') IS NOT 'text')
    THEN 1 ELSE RAISE(ABORT,'malformed synthetic source') END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM json_each(NEW.payload,'$.reservations') WHERE json_type(value,'$.id') IS NOT 'text' OR
    json_type(value,'$.title') IS NOT 'text' OR length(json_extract(value,'$.title'))=0 OR
    json_type(value,'$.sourceId') IS NOT 'text' OR json_type(value,'$.sourceReference') IS NOT 'text')
    THEN 1 ELSE RAISE(ABORT,'malformed synthetic reservation') END;
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM json_each(NEW.payload,'$.itinerary') WHERE json_type(value,'$.id') IS NOT 'text' OR
    json_type(value,'$.title') IS NOT 'text' OR length(json_extract(value,'$.title'))=0 OR
    json_type(value,'$.sourceId') IS NOT 'text' OR json_type(value,'$.sourceReference') IS NOT 'text' OR
    (json_extract(value,'$.dateOnly')=1 AND (json_type(value,'$.localDate') IS NOT 'text' OR
      date(json_extract(value,'$.localDate')) IS NOT json_extract(value,'$.localDate'))) OR
    (json_extract(value,'$.dateOnly')=0 AND (json_type(value,'$.startsAtUtc') IS NOT 'text' OR json_type(value,'$.timeZone') IS NOT 'text')))
    THEN 1 ELSE RAISE(ABORT,'malformed synthetic itinerary') END;
  INSERT INTO sources(id,trip_id,key,reference,type,status,checked_at,url)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.reference'),
      json_extract(value,'$.type'),json_extract(value,'$.status'),json_extract(value,'$.checkedAt'),json_extract(value,'$.url')
    FROM json_each(NEW.payload,'$.sources');
  INSERT INTO reservations(id,trip_id,key,title,category,reference,status,source_id,source_reference,starts_at_utc,ends_at_utc,time_zone)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.title'),
      json_extract(value,'$.category'),json_extract(value,'$.reference'),json_extract(value,'$.status'),
      json_extract(value,'$.sourceId'),json_extract(value,'$.sourceReference'),json_extract(value,'$.startsAtUtc'),
      json_extract(value,'$.endsAtUtc'),json_extract(value,'$.timeZone')
    FROM json_each(NEW.payload,'$.reservations');
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM json_each(NEW.payload,'$.conflicts') c JOIN reservations r ON r.id=json_extract(c.value,'$.targetId')
    WHERE r.trip_id=NEW.trip_id AND r.status='confirmed') THEN 1 ELSE RAISE(ABORT,'conflicting reservation cannot be confirmed') END;
  INSERT INTO itinerary_entries(id,trip_id,key,title,kind,status,source_id,source_reference,reservation_id,local_date,starts_at_utc,ends_at_utc,time_zone,date_only,position)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.title'),
      json_extract(value,'$.kind'),json_extract(value,'$.status'),json_extract(value,'$.sourceId'),json_extract(value,'$.sourceReference'),
      json_extract(value,'$.reservationId'),json_extract(value,'$.localDate'),json_extract(value,'$.startsAtUtc'),
      json_extract(value,'$.endsAtUtc'),json_extract(value,'$.timeZone'),json_extract(value,'$.dateOnly'),json_extract(value,'$.position')
    FROM json_each(NEW.payload,'$.itinerary');
  INSERT INTO documents(trip_id,key,object_key,created_by,created_at)
    SELECT NEW.trip_id,json_extract(value,'$.key'),NEW.trip_id||'.'||json_extract(value,'$.key'),NEW.actor_id,NEW.created_at
    FROM json_each(NEW.payload,'$.documents');
  INSERT INTO travel_documents(id,trip_id,key,source_id,source_reference,title,media_type,status)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.sourceId'),json_extract(value,'$.sourceReference'),
      json_extract(value,'$.title'),json_extract(value,'$.mediaType'),json_extract(value,'$.status')
    FROM json_each(NEW.payload,'$.documents');
  INSERT INTO conflicts(id,trip_id,target_type,target_id,source_id,other_source_id,detail)
    SELECT json_extract(value,'$.id'),NEW.trip_id,'reservation',json_extract(value,'$.targetId'),json_extract(value,'$.sourceId'),
      json_extract(value,'$.otherSourceId'),json_extract(value,'$.detail')
    FROM json_each(NEW.payload,'$.conflicts');
  INSERT INTO transportation_legs(id,trip_id,key,title,source_id,source_reference,reservation_id,origin,destination,starts_at_utc,ends_at_utc,time_zone,buffer_minutes,required_buffer_minutes,status)
    SELECT json_extract(value,'$.id'),NEW.trip_id,json_extract(value,'$.key'),json_extract(value,'$.title'),
      json_extract(value,'$.sourceId'),json_extract(value,'$.sourceReference'),json_extract(value,'$.reservationId'),
      json_extract(value,'$.origin'),json_extract(value,'$.destination'),json_extract(value,'$.startsAtUtc'),json_extract(value,'$.endsAtUtc'),
      json_extract(value,'$.timeZone'),json_extract(value,'$.bufferMinutes'),json_extract(value,'$.requiredBufferMinutes'),json_extract(value,'$.status')
    FROM json_each(NEW.payload,'$.transportation');
  INSERT INTO travel_readiness(trip_id,display_time_zone,dietary_requirement,suitable_options,entry_requirement,entry_status,source_id,source_reference,source_url,checked_at)
    SELECT NEW.trip_id,json_extract(NEW.payload,'$.readiness.displayTimeZone'),json_extract(NEW.payload,'$.readiness.dietaryRequirement'),
      json_extract(NEW.payload,'$.readiness.suitableOptions'),json_extract(NEW.payload,'$.readiness.entryRequirement'),
      json_extract(NEW.payload,'$.readiness.entryStatus'),json_extract(NEW.payload,'$.readiness.sourceId'),
      json_extract(NEW.payload,'$.readiness.sourceReference'),json_extract(NEW.payload,'$.readiness.sourceUrl'),json_extract(NEW.payload,'$.readiness.checkedAt');
  SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM reservations r JOIN sources s ON s.id=r.source_id WHERE r.trip_id=NEW.trip_id AND r.source_reference<>s.reference)
    AND NOT EXISTS(SELECT 1 FROM itinerary_entries i JOIN sources s ON s.id=i.source_id WHERE i.trip_id=NEW.trip_id AND i.source_reference<>s.reference)
    AND NOT EXISTS(SELECT 1 FROM travel_documents d JOIN sources s ON s.id=d.source_id WHERE d.trip_id=NEW.trip_id AND d.source_reference<>s.reference)
    AND NOT EXISTS(SELECT 1 FROM transportation_legs l JOIN sources s ON s.id=l.source_id WHERE l.trip_id=NEW.trip_id AND l.source_reference<>s.reference)
    AND NOT EXISTS(SELECT 1 FROM travel_readiness r JOIN sources s ON s.id=r.source_id WHERE r.trip_id=NEW.trip_id AND r.source_reference<>s.reference)
    THEN 1 ELSE RAISE(ABORT,'source reference mismatch') END;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'import.synthetic',NEW.created_at);
  UPDATE trip_imports SET payload='{}' WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(2,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
