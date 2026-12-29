CREATE TABLE IF NOT EXISTS m02_reservation_create_commands (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), actor_id TEXT NOT NULL REFERENCES users(id),
  idempotency_key TEXT NOT NULL, fingerprint TEXT NOT NULL, result TEXT NOT NULL CHECK(json_valid(result)),
  created_at TEXT NOT NULL, UNIQUE(trip_id,actor_id,idempotency_key)
);
CREATE TRIGGER IF NOT EXISTS m02_reservation_create_command AFTER INSERT ON m02_reservation_create_commands
BEGIN
  INSERT INTO m02_reservation_commands(id,kind,trip_id,actor_id,reservation_id,key,title,category,status,starts_at_utc,ends_at_utc,time_zone,source_id,revision,created_at)
    VALUES(NEW.id,'create',NEW.trip_id,NEW.actor_id,json_extract(NEW.result,'$.id'),json_extract(NEW.result,'$.key'),
      json_extract(NEW.result,'$.title'),json_extract(NEW.result,'$.category'),json_extract(NEW.result,'$.status'),
      json_extract(NEW.result,'$.startsAtUtc'),json_extract(NEW.result,'$.endsAtUtc'),json_extract(NEW.result,'$.timeZone'),
      json_extract(NEW.result,'$.sourceId'),0,NEW.created_at);
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(22,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
