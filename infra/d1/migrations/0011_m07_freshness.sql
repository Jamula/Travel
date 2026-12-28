CREATE TABLE IF NOT EXISTS m07_reminder_sources (
  reminder_id TEXT PRIMARY KEY REFERENCES m07_reminders(id) ON DELETE CASCADE,
  trip_id TEXT NOT NULL REFERENCES trips(id), source_key TEXT NOT NULL CHECK(length(source_key) BETWEEN 1 AND 100)
);
CREATE INDEX IF NOT EXISTS m07_reminder_sources_trip ON m07_reminder_sources(trip_id,source_key);
CREATE TABLE IF NOT EXISTS m07_reminder_source_commands (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL, key TEXT NOT NULL, kind TEXT NOT NULL, message TEXT NOT NULL,
  due_at TEXT NOT NULL, idempotency_key TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, source_key TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS m07_reminder_source_schedule AFTER INSERT ON m07_reminder_source_commands
BEGIN
  INSERT INTO m07_reminders(id,trip_id,key,kind,message,due_at,idempotency_key,created_at,updated_at)
    VALUES(NEW.id,NEW.trip_id,NEW.key,NEW.kind,NEW.message,NEW.due_at,NEW.idempotency_key,NEW.created_at,NEW.updated_at);
  INSERT INTO m07_reminder_sources(reminder_id,trip_id,source_key) VALUES(NEW.id,NEW.trip_id,NEW.source_key);
  DELETE FROM m07_reminder_source_commands WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(11,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
