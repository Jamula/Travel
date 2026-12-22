-- M06: provider-neutral event, credential revocation and import-only fallback metadata.
-- No provider secrets, raw event payloads or private trip content are stored.
CREATE TABLE IF NOT EXISTS integration_credentials (
  trip_id TEXT NOT NULL REFERENCES trips(id), kind TEXT NOT NULL CHECK(kind IN ('email','calendar','travel','loyalty','credit-card')),
  provider TEXT NOT NULL, credential_id TEXT NOT NULL, revoked_at TEXT NOT NULL,
  PRIMARY KEY(trip_id,provider,credential_id)
);
CREATE TABLE IF NOT EXISTS integration_events (
  trip_id TEXT NOT NULL REFERENCES trips(id), kind TEXT NOT NULL CHECK(kind IN ('email','calendar','travel','loyalty','credit-card')),
  provider TEXT NOT NULL, event_id TEXT NOT NULL, sequence INTEGER NOT NULL CHECK(sequence>0), occurred_at TEXT NOT NULL,
  subject_id TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('unverified','suggested','confirmed','cancelled','conflicted')),
  event_hash TEXT NOT NULL CHECK(length(event_hash)=64), attempts INTEGER NOT NULL CHECK(attempts>=1),
  PRIMARY KEY(trip_id,kind,provider,event_id)
);
CREATE INDEX IF NOT EXISTS integration_events_by_subject ON integration_events(trip_id,kind,provider,subject_id,sequence);
CREATE TABLE IF NOT EXISTS integration_state (
  trip_id TEXT NOT NULL REFERENCES trips(id), kind TEXT NOT NULL CHECK(kind IN ('email','calendar','travel','loyalty','credit-card')),
  provider TEXT NOT NULL, subject_id TEXT NOT NULL, event_id TEXT NOT NULL, sequence INTEGER NOT NULL CHECK(sequence>0),
  occurred_at TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('unverified','suggested','confirmed','cancelled','conflicted')),
  PRIMARY KEY(trip_id,kind,provider,subject_id),
  FOREIGN KEY(trip_id,kind,provider,event_id) REFERENCES integration_events(trip_id,kind,provider,event_id)
);
CREATE TRIGGER IF NOT EXISTS m06_integration_state AFTER INSERT ON integration_events
BEGIN
  INSERT INTO integration_state(trip_id,kind,provider,subject_id,event_id,sequence,occurred_at,status)
    VALUES(NEW.trip_id,NEW.kind,NEW.provider,NEW.subject_id,NEW.event_id,NEW.sequence,NEW.occurred_at,NEW.status)
    ON CONFLICT(trip_id,kind,provider,subject_id) DO UPDATE SET event_id=excluded.event_id,sequence=excluded.sequence,
      occurred_at=excluded.occurred_at,status=excluded.status WHERE excluded.sequence>integration_state.sequence;
END;
CREATE TABLE IF NOT EXISTS integration_fallbacks (
  trip_id TEXT NOT NULL REFERENCES trips(id), kind TEXT NOT NULL CHECK(kind IN ('email','calendar','travel','loyalty','credit-card')),
  provider TEXT NOT NULL, source TEXT NOT NULL, checked_at TEXT NOT NULL, automatic_sync INTEGER NOT NULL DEFAULT 0 CHECK(automatic_sync=0),
  PRIMARY KEY(trip_id,kind,provider)
);
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(6,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
