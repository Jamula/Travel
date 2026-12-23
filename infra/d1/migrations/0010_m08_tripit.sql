CREATE TABLE IF NOT EXISTS tripit_state (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), owner_id TEXT NOT NULL REFERENCES users(id),
  kind TEXT NOT NULL CHECK(kind IN ('request','access')), token TEXT NOT NULL, secret TEXT NOT NULL,
  expires_at TEXT NOT NULL, created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS tripit_state_owner ON tripit_state(trip_id,owner_id,kind);
CREATE TABLE IF NOT EXISTS tripit_drafts (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), owner_id TEXT NOT NULL REFERENCES users(id),
  provider_trip_id TEXT NOT NULL, payload TEXT NOT NULL CHECK(json_valid(payload)), created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
  UNIQUE(trip_id,owner_id,provider_trip_id)
);
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(10,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
