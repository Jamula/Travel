CREATE TABLE IF NOT EXISTS oidc_continuations (
  id TEXT PRIMARY KEY, kind TEXT NOT NULL CHECK(kind IN ('link','unlink')), user_id TEXT NOT NULL,
  provider TEXT NOT NULL, session_id TEXT, subject_hash TEXT, link_id TEXT, expires_at TEXT,
  created_at TEXT NOT NULL, consumed_at TEXT, result TEXT, linked INTEGER NOT NULL DEFAULT 0, generation TEXT
);
CREATE INDEX IF NOT EXISTS oidc_continuations_by_user ON oidc_continuations(user_id,provider,kind);
CREATE TABLE IF NOT EXISTS oidc_generations (
  user_id TEXT NOT NULL, provider TEXT NOT NULL, generation TEXT NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY(user_id,provider)
);
CREATE TRIGGER IF NOT EXISTS m04_oidc_unlink AFTER INSERT ON oidc_continuations WHEN NEW.kind='unlink'
BEGIN
  DELETE FROM external_identity_links WHERE user_id=NEW.user_id AND provider=NEW.provider;
  INSERT INTO oidc_generations(user_id,provider,generation,updated_at) VALUES(NEW.user_id,NEW.provider,NEW.id,NEW.created_at)
    ON CONFLICT(user_id,provider) DO UPDATE SET generation=excluded.generation,updated_at=excluded.updated_at;
  DELETE FROM oidc_continuations WHERE id=NEW.id AND kind='unlink';
END;
CREATE TRIGGER IF NOT EXISTS m04_oidc_complete AFTER UPDATE OF consumed_at ON oidc_continuations
WHEN NEW.kind='link' AND NEW.consumed_at IS NOT NULL AND OLD.consumed_at IS NULL AND NEW.result='linked'
  AND NOT EXISTS (SELECT 1 FROM external_identity_links WHERE user_id=NEW.user_id AND provider=NEW.provider AND subject_hash=NEW.subject_hash)
BEGIN
  INSERT INTO external_identity_commands(id,user_id,provider,subject_hash,created_at)
    VALUES(NEW.link_id,NEW.user_id,NEW.provider,NEW.subject_hash,NEW.consumed_at);
END;
CREATE TRIGGER IF NOT EXISTS m04_oidc_expire AFTER INSERT ON oidc_continuations WHEN NEW.kind='link'
BEGIN
  DELETE FROM oidc_continuations WHERE id IN (SELECT id FROM oidc_continuations WHERE kind='link' AND user_id=NEW.user_id
    AND provider=NEW.provider AND expires_at<NEW.created_at LIMIT 98);
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(10,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
