CREATE TABLE IF NOT EXISTS m05_suggestion_versions (
  trip_id TEXT PRIMARY KEY REFERENCES trips(id), revision INTEGER NOT NULL CHECK(revision>=0)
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
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(13,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
