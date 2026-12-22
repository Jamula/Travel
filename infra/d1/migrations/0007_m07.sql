-- M07: durable reminder handoffs, source freshness and trip-scoped archive entries.
CREATE TABLE IF NOT EXISTS m07_reminders (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), key TEXT NOT NULL, kind TEXT NOT NULL,
  message TEXT NOT NULL, due_at TEXT NOT NULL, idempotency_key TEXT NOT NULL UNIQUE, state TEXT NOT NULL DEFAULT 'pending'
    CHECK(state IN ('pending','submitting','accepted','failed')), attempts INTEGER NOT NULL DEFAULT 0 CHECK(attempts>=0),
  claimed_at TEXT, last_attempt_at TEXT, last_failure TEXT CHECK(last_failure IN ('unavailable','rejected','timeout','provider_failure','interrupted')),
  created_at TEXT NOT NULL, updated_at TEXT NOT NULL, UNIQUE(trip_id,key)
);
CREATE INDEX IF NOT EXISTS m07_reminders_due ON m07_reminders(state,due_at,trip_id);
CREATE INDEX IF NOT EXISTS m07_reminders_trip ON m07_reminders(trip_id,due_at);
CREATE TABLE IF NOT EXISTS m07_reminder_attempts (
  reminder_id TEXT NOT NULL REFERENCES m07_reminders(id), attempt INTEGER NOT NULL CHECK(attempt>=1),
  idempotency_key TEXT NOT NULL, state TEXT NOT NULL CHECK(state IN ('submitting','accepted','failed')),
  failure TEXT CHECK(failure IN ('unavailable','rejected','timeout','provider_failure','interrupted')),
  started_at TEXT NOT NULL, finished_at TEXT, PRIMARY KEY(reminder_id,attempt),
  CHECK((state='failed' AND failure IS NOT NULL AND finished_at IS NOT NULL) OR
    (state='accepted' AND failure IS NULL AND finished_at IS NOT NULL) OR
    (state='submitting' AND failure IS NULL AND finished_at IS NULL))
);
CREATE TABLE IF NOT EXISTS m07_source_freshness (
  trip_id TEXT NOT NULL REFERENCES trips(id), source_id TEXT NOT NULL, stale INTEGER NOT NULL DEFAULT 0 CHECK(stale IN (0,1)),
  max_age_seconds INTEGER CHECK(max_age_seconds BETWEEN 1 AND 31536000), updated_at TEXT NOT NULL,
  PRIMARY KEY(trip_id,source_id), FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id)
);
CREATE TABLE IF NOT EXISTS m07_source_commands (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), source_id TEXT NOT NULL, stale INTEGER NOT NULL CHECK(stale IN (0,1)),
  max_age_seconds INTEGER CHECK(max_age_seconds BETWEEN 1 AND 31536000), checked_at TEXT, updated_at TEXT NOT NULL,
  FOREIGN KEY(trip_id,source_id) REFERENCES sources(trip_id,id)
);
CREATE TABLE IF NOT EXISTS m07_archive_entries (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), kind TEXT NOT NULL CHECK(kind IN ('memory','lesson')),
  title TEXT NOT NULL CHECK(length(title) BETWEEN 1 AND 120), body TEXT NOT NULL CHECK(length(body) BETWEEN 1 AND 2000),
  created_at TEXT NOT NULL, updated_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS m07_archive_entries_trip ON m07_archive_entries(trip_id,kind,created_at,id);
CREATE TRIGGER IF NOT EXISTS m07_reminder_attempt AFTER UPDATE OF state ON m07_reminders
WHEN NEW.state<>OLD.state
BEGIN
  INSERT INTO m07_reminder_attempts(reminder_id,attempt,idempotency_key,state,failure,started_at,finished_at)
    SELECT NEW.id,NEW.attempts,NEW.idempotency_key,'submitting',NULL,NEW.claimed_at,NULL
    WHERE NEW.state='submitting';
  UPDATE m07_reminder_attempts SET state=NEW.state,failure=NEW.last_failure,finished_at=NEW.updated_at
    WHERE reminder_id=NEW.id AND attempt=NEW.attempts AND NEW.state IN ('accepted','failed');
END;
CREATE TRIGGER IF NOT EXISTS m07_source_update AFTER INSERT ON m07_source_commands
BEGIN
  UPDATE sources SET checked_at=NEW.checked_at WHERE trip_id=NEW.trip_id AND id=NEW.source_id AND NEW.checked_at IS NOT NULL;
  INSERT INTO m07_source_freshness(trip_id,source_id,stale,max_age_seconds,updated_at)
    VALUES(NEW.trip_id,NEW.source_id,NEW.stale,NEW.max_age_seconds,NEW.updated_at)
    ON CONFLICT(trip_id,source_id) DO UPDATE SET stale=excluded.stale,max_age_seconds=excluded.max_age_seconds,updated_at=excluded.updated_at;
  UPDATE m07_source_commands SET checked_at=NULL WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(7,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
