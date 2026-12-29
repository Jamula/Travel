-- M04: role changes invalidate outstanding targeted invitations before member triggers run.
CREATE INDEX IF NOT EXISTS invites_pending_target ON invites(trip_id,target_user_id,expires_at)
  WHERE target_user_id IS NOT NULL AND consumed_at IS NULL;
CREATE TRIGGER IF NOT EXISTS m04_auth_role_invites BEFORE INSERT ON auth_commands
WHEN NEW.kind='member_change' AND EXISTS (
  SELECT 1 FROM trip_members WHERE trip_id=NEW.trip_id AND user_id=NEW.target_user_id AND role<>NEW.role)
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at
    WHERE trip_id=NEW.trip_id AND target_user_id=NEW.target_user_id AND consumed_at IS NULL AND expires_at>NEW.created_at;
END;
CREATE TRIGGER IF NOT EXISTS m04_m03_role_invites BEFORE INSERT ON m03_commands
WHEN NEW.kind='member_change' AND EXISTS (
  SELECT 1 FROM trip_members WHERE trip_id=NEW.trip_id AND user_id=NEW.target_user_id AND role<>NEW.role)
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at
    WHERE trip_id=NEW.trip_id AND target_user_id=NEW.target_user_id AND consumed_at IS NULL AND expires_at>NEW.created_at;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(15,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
