-- M04: removal invalidates only the removed user's outstanding trip invitations.
CREATE TRIGGER IF NOT EXISTS m04_auth_member_invites AFTER INSERT ON auth_commands WHEN NEW.kind='member_remove'
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at
    WHERE trip_id=NEW.trip_id AND target_user_id=NEW.target_user_id AND consumed_at IS NULL AND expires_at>NEW.created_at;
END;
CREATE TRIGGER IF NOT EXISTS m04_m03_member_invites AFTER INSERT ON m03_commands WHEN NEW.kind='member_remove'
BEGIN
  UPDATE invites SET consumed_at=NEW.created_at
    WHERE trip_id=NEW.trip_id AND target_user_id=NEW.target_user_id AND consumed_at IS NULL AND expires_at>NEW.created_at;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(14,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
