-- M01: repeatable, D1/SQLite compatible. Run with wrangler d1 execute --file.
CREATE TABLE IF NOT EXISTS schema_migrations (
  version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS users (
  id TEXT PRIMARY KEY, display_name TEXT NOT NULL CHECK(length(display_name) BETWEEN 1 AND 80),
  is_owner INTEGER NOT NULL DEFAULT 0 CHECK(is_owner IN (0,1)), created_at TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS one_global_owner ON users(is_owner) WHERE is_owner=1;
CREATE TABLE IF NOT EXISTS trips (
  id TEXT PRIMARY KEY, slug TEXT NOT NULL UNIQUE, title TEXT NOT NULL CHECK(length(title) BETWEEN 1 AND 120),
  revision INTEGER NOT NULL DEFAULT 1 CHECK(revision>=1), created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
  updated_by TEXT REFERENCES users(id)
);
CREATE TABLE IF NOT EXISTS trip_members (
  trip_id TEXT NOT NULL REFERENCES trips(id), user_id TEXT NOT NULL REFERENCES users(id),
  role TEXT NOT NULL CHECK(role IN ('owner','editor','viewer')), created_at TEXT NOT NULL,
  PRIMARY KEY(trip_id,user_id)
);
CREATE INDEX IF NOT EXISTS members_by_user ON trip_members(user_id,trip_id);
CREATE TABLE IF NOT EXISTS sessions (
  id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id), token_hash TEXT NOT NULL UNIQUE,
  csrf_hash TEXT NOT NULL, expires_at TEXT NOT NULL, created_at TEXT NOT NULL, revoked_at TEXT, revoked_by TEXT REFERENCES users(id)
);
CREATE INDEX IF NOT EXISTS sessions_by_user ON sessions(user_id,expires_at);
CREATE TABLE IF NOT EXISTS invites (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), created_by TEXT NOT NULL REFERENCES users(id),
  target_user_id TEXT REFERENCES users(id), role TEXT NOT NULL CHECK(role IN ('owner','editor','viewer')),
  token_hash TEXT NOT NULL UNIQUE, expires_at TEXT NOT NULL, created_at TEXT NOT NULL,
  consumed_at TEXT, consumed_by TEXT REFERENCES users(id)
);
CREATE TABLE IF NOT EXISTS recovery_tokens (
  token_hash TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id), expires_at TEXT NOT NULL,
  created_at TEXT NOT NULL, used_at TEXT
);
CREATE INDEX IF NOT EXISTS recovery_by_user ON recovery_tokens(user_id);
CREATE TABLE IF NOT EXISTS audit_events (
  id TEXT PRIMARY KEY, actor_id TEXT REFERENCES users(id), trip_id TEXT REFERENCES trips(id),
  action TEXT NOT NULL, revision INTEGER, created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS audit_by_trip ON audit_events(trip_id,created_at);
CREATE TABLE IF NOT EXISTS documents (
  trip_id TEXT NOT NULL REFERENCES trips(id), key TEXT NOT NULL, object_key TEXT NOT NULL UNIQUE,
  created_by TEXT NOT NULL REFERENCES users(id), created_at TEXT NOT NULL, PRIMARY KEY(trip_id,key)
);
-- D1's single-statement query contract is preserved: triggers make auth state transitions atomic.
-- The command row is a durable idempotency key; sensitive inputs are cleared by each trigger.
CREATE TABLE IF NOT EXISTS auth_commands (
  id TEXT PRIMARY KEY, kind TEXT NOT NULL CHECK(kind IN ('bootstrap','redeem','recovery','recovery_rotate','member_change','member_remove')),
  user_id TEXT NOT NULL, trip_id TEXT, token_hash TEXT, session_hash TEXT, session_id TEXT, csrf_hash TEXT,
  display_name TEXT, role TEXT, expires_at TEXT, session_expires_at TEXT, trip_title TEXT, trip_slug TEXT,
  recovery_hash TEXT, target_user_id TEXT, created_at TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS m01_bootstrap AFTER INSERT ON auth_commands WHEN NEW.kind='bootstrap'
BEGIN
  INSERT INTO users(id,display_name,is_owner,created_at) VALUES(NEW.user_id,NEW.display_name,1,NEW.created_at);
  INSERT INTO trips(id,slug,title,revision,created_at,updated_at)
    VALUES(NEW.trip_id,NEW.trip_slug,NEW.trip_title,1,NEW.created_at,NEW.created_at);
  INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(NEW.trip_id,NEW.user_id,'owner',NEW.created_at);
  INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at)
    VALUES(NEW.session_id,NEW.user_id,NEW.session_hash,NEW.csrf_hash,NEW.session_expires_at,NEW.created_at);
  INSERT INTO recovery_tokens(token_hash,user_id,expires_at,created_at)
    VALUES(NEW.recovery_hash,NEW.user_id,NEW.expires_at,NEW.created_at);
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,NEW.trip_id,'owner.bootstrap',NEW.created_at);
  UPDATE auth_commands SET display_name=NULL,trip_title=NULL,trip_slug=NULL,session_hash=NULL,csrf_hash=NULL,recovery_hash=NULL,token_hash=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m01_redeem AFTER INSERT ON auth_commands WHEN NEW.kind='redeem'
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at,consumed_by=COALESCE(target_user_id,NEW.user_id)
    WHERE token_hash=NEW.token_hash AND consumed_at IS NULL AND expires_at>NEW.created_at;
  INSERT INTO users(id,display_name,is_owner,created_at)
    SELECT NEW.user_id,NEW.display_name,0,NEW.created_at FROM invites i
    WHERE i.token_hash=NEW.token_hash AND i.target_user_id IS NULL;
  INSERT INTO trip_members(trip_id,user_id,role,created_at)
    SELECT i.trip_id,COALESCE(i.target_user_id,NEW.user_id),i.role,NEW.created_at FROM invites i
    WHERE i.token_hash=NEW.token_hash
    ON CONFLICT(trip_id,user_id) DO UPDATE SET role=excluded.role;
  INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at)
    SELECT NEW.session_id,COALESCE(i.target_user_id,NEW.user_id),NEW.session_hash,NEW.csrf_hash,NEW.session_expires_at,NEW.created_at
    FROM invites i WHERE i.token_hash=NEW.token_hash;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,NEW.trip_id,'invite.redeem',NEW.created_at);
  UPDATE auth_commands SET display_name=NULL,session_hash=NULL,csrf_hash=NULL,token_hash=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m01_recovery AFTER INSERT ON auth_commands WHEN NEW.kind='recovery'
BEGIN
  UPDATE recovery_tokens SET used_at=NEW.created_at WHERE token_hash=NEW.token_hash AND used_at IS NULL AND expires_at>NEW.created_at;
  UPDATE sessions SET revoked_at=NEW.created_at,revoked_by=NEW.user_id WHERE user_id=NEW.user_id AND revoked_at IS NULL;
  INSERT INTO recovery_tokens(token_hash,user_id,expires_at,created_at)
    VALUES(NEW.recovery_hash,NEW.user_id,NEW.expires_at,NEW.created_at);
  INSERT INTO sessions(id,user_id,token_hash,csrf_hash,expires_at,created_at)
    VALUES(NEW.session_id,NEW.user_id,NEW.session_hash,NEW.csrf_hash,NEW.session_expires_at,NEW.created_at);
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,NULL,'owner.recovery',NEW.created_at);
  UPDATE auth_commands SET session_hash=NULL,csrf_hash=NULL,recovery_hash=NULL,token_hash=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m01_recovery_rotate AFTER INSERT ON auth_commands WHEN NEW.kind='recovery_rotate'
BEGIN
  UPDATE recovery_tokens SET used_at=NEW.created_at WHERE user_id=NEW.user_id AND used_at IS NULL;
  INSERT INTO recovery_tokens(token_hash,user_id,expires_at,created_at)
    VALUES(NEW.recovery_hash,NEW.user_id,NEW.expires_at,NEW.created_at);
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,NULL,'owner.recovery.rotate',NEW.created_at);
  UPDATE auth_commands SET recovery_hash=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m01_invite_audit AFTER INSERT ON invites
BEGIN
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.created_by,NEW.trip_id,'invite.create',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m01_session_revoke AFTER UPDATE OF revoked_at ON sessions WHEN NEW.revoked_at IS NOT NULL AND OLD.revoked_at IS NULL
BEGIN
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),COALESCE(NEW.revoked_by,NEW.user_id),NULL,'session.revoke',NEW.revoked_at);
END;
CREATE TRIGGER IF NOT EXISTS m01_trip_edit AFTER UPDATE OF title ON trips WHEN NEW.title<>OLD.title
BEGIN
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.updated_by,NEW.id,'trip.edit',NEW.revision,NEW.updated_at);
END;
CREATE TRIGGER IF NOT EXISTS m01_member_change AFTER INSERT ON auth_commands WHEN NEW.kind='member_change'
BEGIN
  UPDATE trip_members SET role=NEW.role WHERE trip_id=NEW.trip_id AND user_id=NEW.target_user_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,NEW.trip_id,'member.role',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m01_member_remove AFTER INSERT ON auth_commands WHEN NEW.kind='member_remove'
BEGIN
  DELETE FROM trip_members WHERE trip_id=NEW.trip_id AND user_id=NEW.target_user_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,NEW.trip_id,'member.remove',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m01_document AFTER INSERT ON documents
BEGIN
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.created_by,NEW.trip_id,'document.write',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m01_document_update AFTER UPDATE ON documents
BEGIN
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.created_by,NEW.trip_id,'document.write',NEW.created_at);
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(1,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
