-- M04: bounded, trip/actor-scoped deletion of derived collaboration commands.
CREATE INDEX IF NOT EXISTS collaboration_commands_by_trip_actor ON collaboration_commands(trip_id,actor_id,created_at,id);
-- D1/SQLite foreign keys are enforced; remove dependent conflicts before the command.
CREATE TRIGGER IF NOT EXISTS m04_purge_conflicts BEFORE DELETE ON collaboration_commands
BEGIN
  DELETE FROM collaboration_conflicts WHERE command_id=OLD.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(10,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
