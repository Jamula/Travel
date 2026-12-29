CREATE TABLE IF NOT EXISTS m05_suggestion_versions (
  trip_id TEXT PRIMARY KEY REFERENCES trips(id) ON DELETE CASCADE, revision INTEGER NOT NULL CHECK(revision>=0)
);
CREATE TRIGGER IF NOT EXISTS m05_suggestion_insert AFTER INSERT ON itinerary_entries
BEGIN
  INSERT INTO m05_suggestion_versions(trip_id,revision) VALUES(NEW.trip_id,1)
    ON CONFLICT(trip_id) DO UPDATE SET revision=revision+1;
END;
CREATE TRIGGER IF NOT EXISTS m05_suggestion_update AFTER UPDATE ON itinerary_entries
BEGIN
  INSERT INTO m05_suggestion_versions(trip_id,revision) VALUES(NEW.trip_id,1)
    ON CONFLICT(trip_id) DO UPDATE SET revision=revision+1;
  INSERT INTO m05_suggestion_versions(trip_id,revision) SELECT OLD.trip_id,1 WHERE OLD.trip_id<>NEW.trip_id
    ON CONFLICT(trip_id) DO UPDATE SET revision=revision+1;
END;
CREATE TRIGGER IF NOT EXISTS m05_suggestion_delete AFTER DELETE ON itinerary_entries
BEGIN
  INSERT INTO m05_suggestion_versions(trip_id,revision) VALUES(OLD.trip_id,1)
    ON CONFLICT(trip_id) DO UPDATE SET revision=revision+1;
END;
CREATE TRIGGER IF NOT EXISTS m05_suggestion_source AFTER INSERT ON m07_source_commands
BEGIN
  INSERT INTO m05_suggestion_versions(trip_id,revision) VALUES(NEW.trip_id,1)
    ON CONFLICT(trip_id) DO UPDATE SET revision=revision+1;
END;
-- The clone audit also references trips without cascading and must not prevent rollback.
CREATE TRIGGER IF NOT EXISTS m05_suggestion_clone_rollback BEFORE DELETE ON trips
WHEN EXISTS (SELECT 1 FROM audit_events WHERE trip_id=OLD.id AND action='template.clone')
BEGIN
  DELETE FROM audit_events WHERE trip_id=OLD.id AND action='template.clone';
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(21,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
