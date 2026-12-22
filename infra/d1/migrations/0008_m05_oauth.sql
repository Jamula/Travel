-- M05: optional external OAuth subject binding for an existing trip grant.
CREATE TABLE IF NOT EXISTS mcp_oauth_bindings (
  grant_id TEXT PRIMARY KEY REFERENCES mcp_grants(id), issuer TEXT NOT NULL, subject_hash TEXT NOT NULL,
  bound_at TEXT NOT NULL, UNIQUE(issuer,subject_hash)
);
CREATE TRIGGER IF NOT EXISTS m05_oauth_clear_stale BEFORE INSERT ON mcp_oauth_bindings
BEGIN
  DELETE FROM mcp_oauth_bindings WHERE grant_id<>NEW.grant_id AND issuer=NEW.issuer AND subject_hash=NEW.subject_hash
    AND NOT EXISTS(SELECT 1 FROM mcp_grants g JOIN sessions s ON s.id=g.session_id AND s.user_id=g.actor_id
      WHERE g.id=mcp_oauth_bindings.grant_id AND g.revoked_at IS NULL AND g.expires_at>NEW.bound_at
        AND s.revoked_at IS NULL AND s.expires_at>NEW.bound_at);
END;
CREATE TRIGGER IF NOT EXISTS m05_oauth_revoke AFTER UPDATE OF revoked_at ON mcp_grants WHEN NEW.revoked_at IS NOT NULL
BEGIN
  DELETE FROM mcp_oauth_bindings WHERE grant_id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(8,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
