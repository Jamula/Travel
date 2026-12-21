-- M04: trip-scoped collaboration, durable replay and optional external identity links.
CREATE TABLE IF NOT EXISTS collaboration_messages (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), author_id TEXT NOT NULL REFERENCES users(id),
  kind TEXT NOT NULL CHECK(kind IN ('message','suggestion')), body TEXT NOT NULL CHECK(length(body) BETWEEN 1 AND 2000),
  revision INTEGER NOT NULL DEFAULT 1 CHECK(revision>=1), created_at TEXT NOT NULL, updated_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS collaboration_messages_by_trip ON collaboration_messages(trip_id,created_at,id);
CREATE TABLE IF NOT EXISTS collaboration_commands (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), actor_id TEXT NOT NULL REFERENCES users(id),
  operation TEXT NOT NULL, key TEXT NOT NULL, fingerprint TEXT NOT NULL, resource_id TEXT NOT NULL,
  revision INTEGER, status TEXT NOT NULL CHECK(status IN ('applied','conflicted')), created_at TEXT NOT NULL,
  message_kind TEXT, body TEXT,
  UNIQUE(trip_id,actor_id,key)
);
CREATE INDEX IF NOT EXISTS collaboration_commands_by_trip ON collaboration_commands(trip_id,created_at);
CREATE TABLE IF NOT EXISTS collaboration_conflicts (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id), actor_id TEXT NOT NULL REFERENCES users(id),
  command_id TEXT NOT NULL UNIQUE REFERENCES collaboration_commands(id), resource_id TEXT NOT NULL,
  operation TEXT NOT NULL, expected_revision INTEGER NOT NULL, current_revision INTEGER NOT NULL, created_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS collaboration_conflicts_by_trip ON collaboration_conflicts(trip_id,created_at);
CREATE TABLE IF NOT EXISTS external_identity_links (
  id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id), provider TEXT NOT NULL, subject_hash TEXT NOT NULL,
  linked_at TEXT NOT NULL, UNIQUE(provider,subject_hash), UNIQUE(user_id,provider)
);
CREATE TABLE IF NOT EXISTS external_identity_commands (
  id TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id), provider TEXT NOT NULL,
  subject_hash TEXT NOT NULL, created_at TEXT NOT NULL, UNIQUE(user_id,provider)
);
CREATE TRIGGER IF NOT EXISTS m04_message_create AFTER INSERT ON collaboration_commands
WHEN NEW.operation='message.create' AND NEW.status='applied'
BEGIN
  INSERT INTO collaboration_messages(id,trip_id,author_id,kind,body,revision,created_at,updated_at)
    VALUES(NEW.resource_id,NEW.trip_id,NEW.actor_id,NEW.message_kind,NEW.body,1,NEW.created_at,NEW.created_at);
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'collaboration.message.create',
      (SELECT revision FROM trips WHERE id=NEW.trip_id),NEW.created_at);
  UPDATE collaboration_commands SET body=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m04_message_edit AFTER INSERT ON collaboration_commands
WHEN NEW.operation='message.edit' AND NEW.status='applied'
BEGIN
  UPDATE collaboration_messages SET body=NEW.body,revision=revision+1,updated_at=NEW.created_at
    WHERE id=NEW.resource_id AND trip_id=NEW.trip_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'collaboration.message.edit',
      (SELECT revision FROM trips WHERE id=NEW.trip_id),NEW.created_at);
  UPDATE collaboration_commands SET body=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m04_trip_edit AFTER INSERT ON collaboration_commands
WHEN NEW.operation='trip.edit' AND NEW.status='applied'
BEGIN
  UPDATE trips SET title=NEW.body,revision=revision+1,updated_at=NEW.created_at,updated_by=NEW.actor_id
    WHERE id=NEW.trip_id AND title<>NEW.body;
  UPDATE collaboration_commands SET body=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m04_conflict AFTER INSERT ON collaboration_commands
WHEN NEW.status='conflicted'
BEGIN
  INSERT INTO collaboration_conflicts(id,trip_id,actor_id,command_id,resource_id,operation,expected_revision,current_revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.trip_id,NEW.actor_id,NEW.id,NEW.resource_id,NEW.operation,NEW.revision,
      CASE WHEN NEW.operation='message.edit' THEN (SELECT revision FROM collaboration_messages WHERE id=NEW.resource_id)
        ELSE (SELECT revision FROM trips WHERE id=NEW.trip_id) END,NEW.created_at);
  UPDATE collaboration_commands SET body=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m04_identity_link AFTER INSERT ON external_identity_commands
BEGIN
  INSERT INTO external_identity_links(id,user_id,provider,subject_hash,linked_at)
    VALUES(NEW.id,NEW.user_id,NEW.provider,NEW.subject_hash,NEW.created_at);
  INSERT INTO audit_events(id,actor_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.user_id,'identity.link',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m04_identity_unlink AFTER DELETE ON external_identity_links
BEGIN
  DELETE FROM external_identity_commands WHERE user_id=OLD.user_id AND provider=OLD.provider;
  INSERT INTO audit_events(id,actor_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),OLD.user_id,'identity.unlink',strftime('%Y-%m-%dT%H:%M:%fZ','now'));
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(4,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
