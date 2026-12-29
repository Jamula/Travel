-- M04: cancellation attribution and redemption role fencing.
CREATE TABLE IF NOT EXISTS invite_cancel_commands (
  id TEXT PRIMARY KEY, invite_id TEXT NOT NULL REFERENCES invites(id), trip_id TEXT NOT NULL REFERENCES trips(id),
  actor_id TEXT NOT NULL REFERENCES users(id), created_at TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS m04_invite_cancel AFTER INSERT ON invite_cancel_commands
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at
    WHERE id=NEW.invite_id AND trip_id=NEW.trip_id AND consumed_at IS NULL;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    SELECT lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'invite.cancel',NEW.created_at
    WHERE changes()>0;
END;
CREATE TRIGGER IF NOT EXISTS m04_redeem_role_invites BEFORE INSERT ON auth_commands
WHEN NEW.kind='redeem' AND EXISTS (
  SELECT 1 FROM invites i JOIN trip_members m ON m.trip_id=i.trip_id AND m.user_id=i.target_user_id
  WHERE i.token_hash=NEW.token_hash AND i.consumed_at IS NULL AND i.expires_at>NEW.created_at AND m.role<>i.role)
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at
    WHERE trip_id=NEW.trip_id AND target_user_id=NEW.user_id AND token_hash<>NEW.token_hash
      AND consumed_at IS NULL AND expires_at>NEW.created_at;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(17,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
