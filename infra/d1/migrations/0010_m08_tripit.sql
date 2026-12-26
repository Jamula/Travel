CREATE TABLE IF NOT EXISTS tripit_state (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), owner_id TEXT NOT NULL REFERENCES users(id),
  kind TEXT NOT NULL CHECK(kind IN ('request','access')), token TEXT NOT NULL, secret TEXT NOT NULL,
  expires_at TEXT NOT NULL, created_at TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, binding TEXT, session_id TEXT
);
CREATE INDEX IF NOT EXISTS tripit_state_owner ON tripit_state(trip_id,owner_id,kind);
CREATE TABLE IF NOT EXISTS tripit_generation (trip_id TEXT NOT NULL REFERENCES trips(id) ON DELETE CASCADE, owner_id TEXT NOT NULL REFERENCES users(id),
  generation INTEGER NOT NULL, PRIMARY KEY(trip_id,owner_id));
CREATE TABLE IF NOT EXISTS tripit_drafts (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), owner_id TEXT NOT NULL REFERENCES users(id),
  provider_trip_id TEXT NOT NULL, payload TEXT NOT NULL CHECK(json_valid(payload)), created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
  generation INTEGER NOT NULL DEFAULT 0, UNIQUE(trip_id,owner_id,provider_trip_id)
);
CREATE TABLE IF NOT EXISTS tripit_callback_commands (id TEXT PRIMARY KEY, access_id TEXT NOT NULL, trip_id TEXT NOT NULL, owner_id TEXT NOT NULL,
  generation INTEGER NOT NULL, token TEXT NOT NULL, secret TEXT NOT NULL, expires_at TEXT NOT NULL, created_at TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS tripit_revoke_commands (id TEXT PRIMARY KEY, access_id TEXT NOT NULL, trip_id TEXT NOT NULL, owner_id TEXT NOT NULL, created_at TEXT NOT NULL);
CREATE TRIGGER IF NOT EXISTS tripit_callback AFTER INSERT ON tripit_callback_commands
BEGIN
  DELETE FROM tripit_state WHERE id=NEW.id;
  INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation)
    VALUES(NEW.access_id,NEW.trip_id,NEW.owner_id,'access',NEW.token,NEW.secret,NEW.expires_at,NEW.created_at,NEW.generation)
    ON CONFLICT(id) DO UPDATE SET token=excluded.token,secret=excluded.secret,expires_at=excluded.expires_at,created_at=excluded.created_at,generation=excluded.generation;
  UPDATE tripit_callback_commands SET token='',secret='' WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_revoke AFTER INSERT ON tripit_revoke_commands
BEGIN
  INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(NEW.trip_id,NEW.owner_id,1)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=generation+1;
  DELETE FROM tripit_state WHERE id=NEW.access_id;
  DELETE FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND kind='request';
  DELETE FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_revoke_again AFTER UPDATE ON tripit_revoke_commands
BEGIN
  UPDATE tripit_generation SET generation=generation+1 WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id;
  DELETE FROM tripit_state WHERE id=NEW.access_id;
  DELETE FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND kind='request';
  DELETE FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_owner_change AFTER UPDATE OF role ON trip_members WHEN OLD.role='owner' AND NEW.role!='owner'
BEGIN
  INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(NEW.trip_id,NEW.user_id,1)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=generation+1;
  DELETE FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id;
  DELETE FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_owner_remove AFTER DELETE ON trip_members WHEN OLD.role='owner'
BEGIN
  INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(OLD.trip_id,OLD.user_id,1)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=generation+1;
  DELETE FROM tripit_state WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id;
  DELETE FROM tripit_drafts WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(10,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
