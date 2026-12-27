CREATE INDEX IF NOT EXISTS itinerary_by_trip_order ON itinerary_entries(trip_id,position,key);
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(11,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
