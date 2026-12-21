-- M05: trip-bound MCP grants, exact approvals and durable command/effect idempotency.
CREATE TABLE IF NOT EXISTS mcp_grants (
  id TEXT PRIMARY KEY, actor_id TEXT NOT NULL REFERENCES users(id), trip_id TEXT NOT NULL REFERENCES trips(id),
  session_id TEXT NOT NULL REFERENCES sessions(id), token_hash TEXT NOT NULL UNIQUE,
  scope TEXT NOT NULL CHECK(scope IN ('read','write')), created_at TEXT NOT NULL, expires_at TEXT NOT NULL, revoked_at TEXT
);
CREATE INDEX IF NOT EXISTS mcp_grants_by_session ON mcp_grants(session_id,revoked_at);
CREATE TABLE IF NOT EXISTS mcp_approvals (
  id TEXT PRIMARY KEY, actor_id TEXT NOT NULL REFERENCES users(id), trip_id TEXT NOT NULL REFERENCES trips(id),
  action TEXT NOT NULL, target TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, consumed_at TEXT, rejected_at TEXT,
  command_id TEXT
);
CREATE INDEX IF NOT EXISTS mcp_approvals_by_actor ON mcp_approvals(actor_id,trip_id);
CREATE TABLE IF NOT EXISTS mcp_commands (
  id TEXT PRIMARY KEY, actor_id TEXT NOT NULL REFERENCES users(id), trip_id TEXT NOT NULL REFERENCES trips(id),
  tool TEXT NOT NULL, request_key TEXT NOT NULL, fingerprint TEXT NOT NULL, result TEXT,
  approval_id TEXT, action TEXT, target TEXT, title TEXT, revision INTEGER, created_at TEXT NOT NULL,
  expires_at TEXT, decision TEXT NOT NULL DEFAULT 'approve' CHECK(decision IN ('approve','reject')), UNIQUE(actor_id,trip_id,request_key)
);
CREATE INDEX IF NOT EXISTS mcp_commands_by_trip ON mcp_commands(trip_id,created_at);
CREATE TABLE IF NOT EXISTS mcp_effects (
  command_id TEXT PRIMARY KEY REFERENCES mcp_commands(id), trip_id TEXT NOT NULL REFERENCES trips(id),
  action TEXT NOT NULL, target TEXT NOT NULL, created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS mcp_effects_by_trip ON mcp_effects(trip_id,created_at);

CREATE TRIGGER IF NOT EXISTS m05_approval AFTER INSERT ON mcp_commands WHEN NEW.tool='travel.approve_action' AND NEW.decision='approve'
BEGIN
  INSERT INTO mcp_approvals(id,actor_id,trip_id,action,target,created_at,expires_at)
    VALUES(NEW.approval_id,NEW.actor_id,NEW.trip_id,NEW.action,NEW.target,NEW.created_at,NEW.expires_at);
  UPDATE mcp_commands SET result=json_object('approvalId',NEW.approval_id,'tripId',NEW.trip_id,'action',NEW.action,
    'target',NEW.target,'decision','approved','expiresAt',NEW.expires_at) WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m05_rejection AFTER INSERT ON mcp_commands WHEN NEW.tool='travel.approve_action' AND NEW.decision='reject'
BEGIN
  UPDATE mcp_approvals SET rejected_at=NEW.created_at
    WHERE actor_id=NEW.actor_id AND trip_id=NEW.trip_id AND action=NEW.action AND target=NEW.target AND consumed_at IS NULL
      AND rejected_at IS NULL AND (NEW.approval_id IS NULL OR id=NEW.approval_id);
  INSERT INTO mcp_approvals(id,actor_id,trip_id,action,target,created_at,expires_at,rejected_at)
    VALUES(NEW.id,NEW.actor_id,NEW.trip_id,NEW.action,NEW.target,NEW.created_at,NEW.expires_at,NEW.created_at);
  UPDATE mcp_commands SET result=json_object('approvalId',NEW.id,'tripId',NEW.trip_id,'action',NEW.action,
    'target',NEW.target,'decision','rejected','expiresAt',NEW.expires_at) WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m05_edit AFTER INSERT ON mcp_commands WHEN NEW.tool='travel.update_trip'
BEGIN
  UPDATE trips SET title=NEW.title,revision=revision+1,updated_at=NEW.created_at,updated_by=NEW.actor_id
    WHERE id=NEW.trip_id AND revision=NEW.revision;
  UPDATE mcp_commands SET result=json_object('tripId',NEW.trip_id,'title',NEW.title,'revision',
    (SELECT revision FROM trips WHERE id=NEW.trip_id)) WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m05_external AFTER INSERT ON mcp_commands WHEN NEW.tool='travel.external_action'
BEGIN
  UPDATE mcp_approvals SET consumed_at=NEW.created_at,command_id=NEW.id
    WHERE id=NEW.approval_id AND actor_id=NEW.actor_id AND trip_id=NEW.trip_id AND action=NEW.action AND target=NEW.target
      AND consumed_at IS NULL AND rejected_at IS NULL AND expires_at>NEW.created_at;
  INSERT INTO mcp_effects(command_id,trip_id,action,target,created_at)
    VALUES(NEW.id,NEW.trip_id,NEW.action,NEW.target,NEW.created_at);
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(NEW.id,NEW.actor_id,NEW.trip_id,'mcp.external_action',(SELECT revision FROM trips WHERE id=NEW.trip_id),NEW.created_at);
  UPDATE mcp_commands SET result=json_object('tripId',NEW.trip_id,'action',NEW.action,'target',NEW.target,
    'effectId',NEW.id,'simulated',json('true')) WHERE id=NEW.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(5,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
