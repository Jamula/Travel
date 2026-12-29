-- M04: targeted redemption atomically reuses the accepting session without issuing another credential.
CREATE TABLE IF NOT EXISTS auth_redeem_commands (
  id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id), trip_id TEXT NOT NULL REFERENCES trips(id),
  token_hash TEXT, session_id TEXT NOT NULL REFERENCES sessions(id), created_at TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS m04_targeted_redeem_role_invites BEFORE INSERT ON auth_redeem_commands
WHEN EXISTS (
  SELECT 1 FROM invites i JOIN trip_members m ON m.trip_id=i.trip_id AND m.user_id=i.target_user_id
  WHERE i.token_hash=NEW.token_hash AND i.consumed_at IS NULL AND i.expires_at>NEW.created_at AND m.role<>i.role)
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at
    WHERE trip_id=NEW.trip_id AND target_user_id=NEW.user_id AND token_hash<>NEW.token_hash
      AND consumed_at IS NULL AND expires_at>NEW.created_at;
END;
CREATE TRIGGER IF NOT EXISTS m04_targeted_redeem AFTER INSERT ON auth_redeem_commands
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at,consumed_by=NEW.user_id
    WHERE token_hash=NEW.token_hash AND target_user_id=NEW.user_id AND consumed_at IS NULL AND expires_at>NEW.created_at;
  INSERT INTO trip_members(trip_id,user_id,role,created_at)
    SELECT i.trip_id,NEW.user_id,i.role,NEW.created_at FROM invites i WHERE i.token_hash=NEW.token_hash
    ON CONFLICT(trip_id,user_id) DO UPDATE SET role=excluded.role;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,NEW.trip_id,'invite.redeem',NEW.created_at);
  UPDATE auth_redeem_commands SET token_hash=NULL WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(19,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
