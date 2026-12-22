-- M05: create a grant and its external binding in the same statement.
CREATE TABLE IF NOT EXISTS mcp_grant_binding_requests (
  id TEXT PRIMARY KEY, actor_id TEXT NOT NULL, trip_id TEXT NOT NULL, session_id TEXT NOT NULL, token_hash TEXT NOT NULL,
  scope TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, issuer TEXT NOT NULL, subject_hash TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS m05_oauth_grant_insert AFTER INSERT ON mcp_grant_binding_requests
BEGIN
  INSERT INTO mcp_grants(id,actor_id,trip_id,session_id,token_hash,scope,created_at,expires_at)
    VALUES(NEW.id,NEW.actor_id,NEW.trip_id,NEW.session_id,NEW.token_hash,NEW.scope,NEW.created_at,NEW.expires_at);
  INSERT INTO mcp_oauth_bindings(grant_id,issuer,subject_hash,bound_at)
    VALUES(NEW.id,NEW.issuer,NEW.subject_hash,NEW.created_at);
  DELETE FROM mcp_grant_binding_requests WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(9,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
