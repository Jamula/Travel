CREATE TABLE IF NOT EXISTS tripit_state (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), owner_id TEXT NOT NULL REFERENCES users(id),
  kind TEXT NOT NULL CHECK(kind IN ('request','access')), token TEXT NOT NULL, secret TEXT NOT NULL,
  expires_at TEXT NOT NULL, created_at TEXT NOT NULL, generation INTEGER NOT NULL DEFAULT 0, binding TEXT, session_id TEXT, credential_id TEXT
);
CREATE INDEX IF NOT EXISTS tripit_state_owner ON tripit_state(trip_id,owner_id,kind);
CREATE TABLE IF NOT EXISTS tripit_generation (trip_id TEXT NOT NULL REFERENCES trips(id) ON DELETE CASCADE, owner_id TEXT NOT NULL REFERENCES users(id),
  generation INTEGER NOT NULL, PRIMARY KEY(trip_id,owner_id));
CREATE TABLE IF NOT EXISTS tripit_drafts (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), owner_id TEXT NOT NULL REFERENCES users(id),
  provider_trip_id TEXT NOT NULL, payload TEXT NOT NULL CHECK(json_valid(payload)), created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
  generation INTEGER NOT NULL DEFAULT 0, UNIQUE(trip_id,owner_id,provider_trip_id)
);
CREATE INDEX IF NOT EXISTS tripit_drafts_owner ON tripit_drafts(trip_id,owner_id,generation);
CREATE TABLE IF NOT EXISTS tripit_cleanup (
  trip_id TEXT NOT NULL REFERENCES trips(id) ON DELETE CASCADE, owner_id TEXT NOT NULL REFERENCES users(id), generation INTEGER NOT NULL,
  PRIMARY KEY(trip_id,owner_id)
);
CREATE TABLE IF NOT EXISTS tripit_cleanup_commands (
  command_id TEXT PRIMARY KEY, id TEXT NOT NULL, kind TEXT NOT NULL, trip_id TEXT NOT NULL, owner_id TEXT NOT NULL, generation INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS tripit_callback_commands (id TEXT PRIMARY KEY, access_id TEXT NOT NULL, trip_id TEXT NOT NULL, owner_id TEXT NOT NULL,
  generation INTEGER NOT NULL, token TEXT NOT NULL, secret TEXT NOT NULL, expires_at TEXT NOT NULL, created_at TEXT NOT NULL, credential_id TEXT);
CREATE TABLE IF NOT EXISTS tripit_revoke_commands (id TEXT PRIMARY KEY, access_id TEXT NOT NULL, trip_id TEXT NOT NULL, owner_id TEXT NOT NULL,
  created_at TEXT NOT NULL, token TEXT, secret TEXT, generation INTEGER NOT NULL, credential_id TEXT);
CREATE TABLE IF NOT EXISTS tripit_revocations (
  id TEXT PRIMARY KEY, credential_id TEXT NOT NULL, token TEXT NOT NULL, secret TEXT NOT NULL, created_at TEXT NOT NULL,
  attempts INTEGER NOT NULL DEFAULT 0, retry_at TEXT, deferred INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS tripit_revocations_owner ON tripit_revocations(credential_id,created_at);
CREATE TRIGGER IF NOT EXISTS tripit_cleanup_batch AFTER INSERT ON tripit_cleanup_commands
BEGIN
  DELETE FROM tripit_state WHERE id=NEW.id AND trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation AND NEW.kind='state';
  DELETE FROM tripit_drafts WHERE id=NEW.id AND trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation AND NEW.kind='draft';
  DELETE FROM tripit_cleanup WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation=NEW.generation
    AND NOT EXISTS(SELECT 1 FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation)
    AND NOT EXISTS(SELECT 1 FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation);
  DELETE FROM tripit_cleanup_commands WHERE command_id=NEW.command_id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_callback AFTER INSERT ON tripit_callback_commands
BEGIN
  INSERT INTO tripit_revocations(id,credential_id,token,secret,created_at)
    SELECT COALESCE(s.credential_id,'tripit:credential:' || s.id || ':' || s.created_at || ':' || NEW.id),s.id,s.token,s.secret,NEW.created_at FROM tripit_state s
    WHERE s.id=NEW.access_id AND s.kind='access' AND s.trip_id=NEW.trip_id AND s.owner_id=NEW.owner_id
      AND (s.token<>NEW.token OR s.secret<>NEW.secret) ON CONFLICT(id) DO NOTHING;
  DELETE FROM tripit_state WHERE id=NEW.id;
  INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation,credential_id)
    VALUES(NEW.access_id,NEW.trip_id,NEW.owner_id,'access',NEW.token,NEW.secret,NEW.expires_at,NEW.created_at,NEW.generation,NEW.credential_id)
    ON CONFLICT(id) DO UPDATE SET token=excluded.token,secret=excluded.secret,expires_at=excluded.expires_at,created_at=excluded.created_at,generation=excluded.generation,credential_id=excluded.credential_id;
  UPDATE tripit_callback_commands SET token='',secret='' WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_revoke AFTER INSERT ON tripit_revoke_commands
BEGIN
  INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(NEW.trip_id,NEW.owner_id,1)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=generation+1;
  INSERT INTO tripit_revocations(id,credential_id,token,secret,created_at)
    SELECT COALESCE(NEW.credential_id,NEW.id || ':' || NEW.generation),NEW.access_id,NEW.token,NEW.secret,NEW.created_at WHERE NEW.token IS NOT NULL AND NEW.secret IS NOT NULL
    ON CONFLICT(id) DO NOTHING;
  DELETE FROM tripit_state WHERE id=NEW.access_id AND kind='access' AND trip_id=NEW.trip_id AND owner_id=NEW.owner_id;
  DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id
    AND kind='request' AND generation<NEW.generation ORDER BY id LIMIT 25);
  DELETE FROM tripit_drafts WHERE id IN (SELECT id FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id
    AND generation<NEW.generation ORDER BY id LIMIT 25);
  INSERT INTO tripit_cleanup(trip_id,owner_id,generation) SELECT NEW.trip_id,NEW.owner_id,NEW.generation WHERE
    EXISTS(SELECT 1 FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation) OR
    EXISTS(SELECT 1 FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=excluded.generation;
  UPDATE tripit_revoke_commands SET token=NULL,secret=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_revoke_again AFTER UPDATE OF created_at ON tripit_revoke_commands
BEGIN
  UPDATE tripit_generation SET generation=generation+1 WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id;
  INSERT INTO tripit_revocations(id,credential_id,token,secret,created_at)
    SELECT COALESCE(NEW.credential_id,NEW.id || ':' || NEW.generation),NEW.access_id,NEW.token,NEW.secret,NEW.created_at WHERE NEW.token IS NOT NULL AND NEW.secret IS NOT NULL
    ON CONFLICT(id) DO NOTHING;
  DELETE FROM tripit_state WHERE id=NEW.access_id AND kind='access' AND trip_id=NEW.trip_id AND owner_id=NEW.owner_id;
  DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id
    AND kind='request' AND generation<NEW.generation ORDER BY id LIMIT 25);
  DELETE FROM tripit_drafts WHERE id IN (SELECT id FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id
    AND generation<NEW.generation ORDER BY id LIMIT 25);
  INSERT INTO tripit_cleanup(trip_id,owner_id,generation) SELECT NEW.trip_id,NEW.owner_id,NEW.generation WHERE
    EXISTS(SELECT 1 FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation) OR
    EXISTS(SELECT 1 FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.owner_id AND generation<NEW.generation)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=excluded.generation;
  UPDATE tripit_revoke_commands SET token=NULL,secret=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS tripit_owner_change AFTER UPDATE OF role ON trip_members WHEN OLD.role='owner' AND NEW.role!='owner'
BEGIN
  INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(NEW.trip_id,NEW.user_id,1)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=generation+1;
  INSERT INTO tripit_revocations(id,credential_id,token,secret,created_at)
    SELECT COALESCE(credential_id,'tripit:credential:' || id || ':' || created_at || ':ownership'),id,token,secret,strftime('%Y-%m-%dT%H:%M:%fZ','now')
    FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id AND kind='access' ON CONFLICT(id) DO NOTHING;
  DELETE FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id AND kind='access';
  DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id
    AND generation<(SELECT generation FROM tripit_generation WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id) ORDER BY id LIMIT 25);
  DELETE FROM tripit_drafts WHERE id IN (SELECT id FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id
    AND generation<(SELECT generation FROM tripit_generation WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id) ORDER BY id LIMIT 25);
  INSERT INTO tripit_cleanup(trip_id,owner_id,generation) SELECT NEW.trip_id,NEW.user_id,generation FROM tripit_generation
    WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id AND (
      EXISTS(SELECT 1 FROM tripit_state WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id AND generation<tripit_generation.generation) OR
      EXISTS(SELECT 1 FROM tripit_drafts WHERE trip_id=NEW.trip_id AND owner_id=NEW.user_id AND generation<tripit_generation.generation))
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=excluded.generation;
END;
CREATE TRIGGER IF NOT EXISTS tripit_owner_remove AFTER DELETE ON trip_members WHEN OLD.role='owner'
BEGIN
  INSERT INTO tripit_generation(trip_id,owner_id,generation) VALUES(OLD.trip_id,OLD.user_id,1)
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=generation+1;
  INSERT INTO tripit_revocations(id,credential_id,token,secret,created_at)
    SELECT COALESCE(credential_id,'tripit:credential:' || id || ':' || created_at || ':ownership'),id,token,secret,strftime('%Y-%m-%dT%H:%M:%fZ','now')
    FROM tripit_state WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id AND kind='access' ON CONFLICT(id) DO NOTHING;
  DELETE FROM tripit_state WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id AND kind='access';
  DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id
    AND generation<(SELECT generation FROM tripit_generation WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id) ORDER BY id LIMIT 25);
  DELETE FROM tripit_drafts WHERE id IN (SELECT id FROM tripit_drafts WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id
    AND generation<(SELECT generation FROM tripit_generation WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id) ORDER BY id LIMIT 25);
  INSERT INTO tripit_cleanup(trip_id,owner_id,generation) SELECT OLD.trip_id,OLD.user_id,generation FROM tripit_generation
    WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id AND (
      EXISTS(SELECT 1 FROM tripit_state WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id AND generation<tripit_generation.generation) OR
      EXISTS(SELECT 1 FROM tripit_drafts WHERE trip_id=OLD.trip_id AND owner_id=OLD.user_id AND generation<tripit_generation.generation))
    ON CONFLICT(trip_id,owner_id) DO UPDATE SET generation=excluded.generation;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(14,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
