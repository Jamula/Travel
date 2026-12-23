-- M04: privacy-safe replay tombstones and one atomic audit event per nonempty purge batch.
CREATE TABLE IF NOT EXISTS collaboration_replay_markers (
  id TEXT PRIMARY KEY
);
CREATE TABLE IF NOT EXISTS collaboration_purge_commands (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), actor_id TEXT NOT NULL REFERENCES users(id),
  target_user_id TEXT REFERENCES users(id), created_at TEXT NOT NULL, commands TEXT, purged INTEGER NOT NULL DEFAULT 0
);
CREATE TRIGGER IF NOT EXISTS m04_purge_batch AFTER INSERT ON collaboration_purge_commands
BEGIN
  UPDATE collaboration_purge_commands SET purged=(
    SELECT COUNT(*) FROM collaboration_commands c JOIN json_each(NEW.commands) j ON c.id=json_extract(j.value,'$.id')
    WHERE c.trip_id=NEW.trip_id AND c.actor_id=NEW.target_user_id
  ) WHERE id=NEW.id;
  INSERT OR IGNORE INTO collaboration_replay_markers(id)
    SELECT json_extract(j.value,'$.hash') FROM json_each(NEW.commands) j
    JOIN collaboration_commands c ON c.id=json_extract(j.value,'$.id')
    WHERE c.trip_id=NEW.trip_id AND c.actor_id=NEW.target_user_id;
  DELETE FROM collaboration_commands WHERE trip_id=NEW.trip_id AND actor_id=NEW.target_user_id
    AND id IN (SELECT json_extract(value,'$.id') FROM json_each(NEW.commands));
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    SELECT lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'collaboration.purge',NEW.created_at
    FROM collaboration_purge_commands WHERE id=NEW.id AND purged>0;
  UPDATE collaboration_purge_commands SET commands=NULL,target_user_id=NULL WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(11,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
