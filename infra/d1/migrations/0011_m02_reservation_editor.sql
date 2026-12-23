-- Manual reservation metadata never supplies booking references or confirmation.
CREATE TABLE IF NOT EXISTS m02_reservation_revisions (
  trip_id TEXT NOT NULL REFERENCES trips(id), reservation_id TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>=1),
  PRIMARY KEY(trip_id,reservation_id), FOREIGN KEY(trip_id,reservation_id) REFERENCES reservations(trip_id,id)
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
  UPDATE reservations SET title=NEW.title,category=NEW.category,status=COALESCE(NEW.status,status),
    starts_at_utc=NEW.starts_at_utc,ends_at_utc=NEW.ends_at_utc,time_zone=NEW.time_zone
    WHERE trip_id=NEW.trip_id AND key=NEW.key AND NEW.kind='edit';
  INSERT INTO m02_reservation_revisions(trip_id,reservation_id,revision)
    SELECT NEW.trip_id,id,NEW.revision+1 FROM reservations WHERE trip_id=NEW.trip_id AND key=NEW.key
    ON CONFLICT(trip_id,reservation_id) DO UPDATE SET revision=excluded.revision;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,CASE WHEN NEW.kind='create' THEN 'reservation.create' ELSE 'reservation.edit' END,
      NEW.revision+1,NEW.created_at);
  UPDATE m02_reservation_commands SET title='',category='',starts_at_utc=NULL,ends_at_utc=NULL,time_zone=NULL WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(11,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
