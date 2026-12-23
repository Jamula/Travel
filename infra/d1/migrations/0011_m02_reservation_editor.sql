-- Manual reservation metadata never supplies booking references or confirmation.
CREATE TABLE IF NOT EXISTS m02_reservation_revisions (
  trip_id TEXT NOT NULL REFERENCES trips(id), reservation_id TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>=1),
  title TEXT, category TEXT, status TEXT, starts_at_utc TEXT, ends_at_utc TEXT, time_zone TEXT,
  PRIMARY KEY(trip_id,reservation_id), FOREIGN KEY(trip_id,reservation_id) REFERENCES reservations(trip_id,id)
);
CREATE TABLE IF NOT EXISTS m02_reservation_edits (
  trip_id TEXT NOT NULL REFERENCES trips(id), reservation_id TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>=2),
  actor_id TEXT NOT NULL REFERENCES users(id), title TEXT NOT NULL, category TEXT NOT NULL, status TEXT NOT NULL,
  starts_at_utc TEXT, ends_at_utc TEXT, time_zone TEXT, created_at TEXT NOT NULL,
  PRIMARY KEY(trip_id,reservation_id,revision), FOREIGN KEY(trip_id,reservation_id) REFERENCES reservations(trip_id,id)
);
CREATE TABLE IF NOT EXISTS m02_reservation_commands (
  id TEXT PRIMARY KEY, kind TEXT NOT NULL CHECK(kind IN ('create','edit')), trip_id TEXT NOT NULL REFERENCES trips(id),
  actor_id TEXT NOT NULL REFERENCES users(id), reservation_id TEXT NOT NULL, key TEXT NOT NULL, title TEXT NOT NULL,
  category TEXT NOT NULL, status TEXT CHECK(status IS NULL OR status IN ('optional','unverified')), starts_at_utc TEXT, ends_at_utc TEXT, time_zone TEXT, source_id TEXT NOT NULL,
  revision INTEGER NOT NULL CHECK(revision>=0), created_at TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS m02_manual_reservation AFTER INSERT ON m02_reservation_commands
BEGIN
  INSERT INTO sources(id,trip_id,key,reference,type,status)
    SELECT NEW.source_id,NEW.trip_id,'manual-reservation','manual:reservation','manual','unverified' WHERE NEW.kind='create'
    ON CONFLICT(trip_id,key) DO NOTHING;
  INSERT INTO reservations(id,trip_id,key,title,category,reference,status,source_id,source_reference,starts_at_utc,ends_at_utc,time_zone)
    SELECT NEW.reservation_id,NEW.trip_id,NEW.key,NEW.title,NEW.category,'',COALESCE(NEW.status,'unverified'),s.id,s.reference,
      NEW.starts_at_utc,NEW.ends_at_utc,NEW.time_zone FROM sources s
    WHERE s.trip_id=NEW.trip_id AND s.key='manual-reservation' AND NEW.kind='create';
  INSERT INTO m02_reservation_revisions(trip_id,reservation_id,revision,title,category,status,starts_at_utc,ends_at_utc,time_zone)
    SELECT NEW.trip_id,r.id,NEW.revision+1,CASE WHEN NEW.kind='edit' THEN NEW.title END,
      CASE WHEN NEW.kind='edit' THEN NEW.category END,      CASE WHEN NEW.kind='edit' THEN CASE WHEN r.status='confirmed' THEN 'unverified' ELSE COALESCE(NEW.status,v.status,r.status) END END,
      CASE WHEN NEW.kind='edit' THEN NEW.starts_at_utc END,CASE WHEN NEW.kind='edit' THEN NEW.ends_at_utc END,
      CASE WHEN NEW.kind='edit' THEN NEW.time_zone END FROM reservations r
    LEFT JOIN m02_reservation_revisions v ON v.trip_id=r.trip_id AND v.reservation_id=r.id
    WHERE r.trip_id=NEW.trip_id AND r.key=NEW.key
    ON CONFLICT(trip_id,reservation_id) DO UPDATE SET revision=excluded.revision,title=excluded.title,category=excluded.category,
      status=excluded.status,starts_at_utc=excluded.starts_at_utc,ends_at_utc=excluded.ends_at_utc,time_zone=excluded.time_zone;
  INSERT INTO m02_reservation_edits(trip_id,reservation_id,revision,actor_id,title,category,status,starts_at_utc,ends_at_utc,time_zone,created_at)
    SELECT NEW.trip_id,r.id,NEW.revision+1,NEW.actor_id,NEW.title,NEW.category,
      CASE WHEN r.status='confirmed' THEN 'unverified' ELSE COALESCE(NEW.status,v.status,r.status) END,
      NEW.starts_at_utc,NEW.ends_at_utc,NEW.time_zone,NEW.created_at FROM reservations r
    LEFT JOIN m02_reservation_revisions v ON v.trip_id=r.trip_id AND v.reservation_id=r.id
    WHERE r.trip_id=NEW.trip_id AND r.key=NEW.key AND NEW.kind='edit';
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,CASE WHEN NEW.kind='create' THEN 'reservation.create' ELSE 'reservation.edit' END,
      NEW.revision+1,NEW.created_at);
  UPDATE m02_reservation_commands SET title='',category='',starts_at_utc=NULL,ends_at_utc=NULL,time_zone=NULL WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(11,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
