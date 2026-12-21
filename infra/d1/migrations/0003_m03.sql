-- M03: independent trip lifecycle, settings, templates and membership commands.
CREATE TABLE IF NOT EXISTS trip_lifecycle (
  trip_id TEXT PRIMARY KEY REFERENCES trips(id), start_date TEXT, end_date TEXT, archived_at TEXT,
  CHECK ((start_date IS NULL AND end_date IS NULL) OR
    (start_date IS NOT NULL AND end_date IS NOT NULL AND end_date>=start_date))
);
CREATE TABLE IF NOT EXISTS trip_settings (
  trip_id TEXT PRIMARY KEY REFERENCES trips(id), budget TEXT, currency TEXT, time_zone TEXT, preferences TEXT
);
CREATE TABLE IF NOT EXISTS trip_templates (
  id TEXT PRIMARY KEY, owner_id TEXT NOT NULL REFERENCES users(id), name TEXT NOT NULL CHECK(length(name) BETWEEN 1 AND 120),
  created_at TEXT NOT NULL, updated_at TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS templates_by_owner ON trip_templates(owner_id);
CREATE TABLE IF NOT EXISTS template_entries (
  id TEXT PRIMARY KEY, template_id TEXT NOT NULL REFERENCES trip_templates(id) ON DELETE CASCADE,
  title TEXT NOT NULL CHECK(length(title) BETWEEN 1 AND 160), day_offset INTEGER NOT NULL CHECK(day_offset>=0),
  sort_order INTEGER NOT NULL CHECK(sort_order>=0)
);
CREATE INDEX IF NOT EXISTS template_entries_by_template ON template_entries(template_id,sort_order,day_offset);
CREATE TABLE IF NOT EXISTS trip_template_entries (
  id TEXT PRIMARY KEY, trip_id TEXT NOT NULL REFERENCES trips(id) ON DELETE CASCADE,
  title TEXT NOT NULL CHECK(length(title) BETWEEN 1 AND 160), day_offset INTEGER NOT NULL CHECK(day_offset>=0),
  sort_order INTEGER NOT NULL CHECK(sort_order>=0)
);
CREATE INDEX IF NOT EXISTS trip_template_entries_by_trip ON trip_template_entries(trip_id,sort_order,day_offset);
CREATE TABLE IF NOT EXISTS m03_commands (
  id TEXT PRIMARY KEY, kind TEXT NOT NULL CHECK(kind IN ('trip_create','trip_settings','trip_archive','trip_restore',
    'template_create','template_update','template_delete','template_clone','member_add','member_change','member_remove')),
  actor_id TEXT NOT NULL REFERENCES users(id), trip_id TEXT, template_id TEXT,
  target_user_id TEXT REFERENCES users(id), title TEXT, slug TEXT, start_date TEXT, end_date TEXT,
  role TEXT CHECK(role IN ('owner','editor','viewer')), revision INTEGER, payload TEXT, created_at TEXT NOT NULL
);
CREATE TRIGGER IF NOT EXISTS m03_trip_create AFTER INSERT ON m03_commands WHEN NEW.kind='trip_create'
BEGIN
  INSERT INTO trips(id,slug,title,revision,created_at,updated_at,updated_by)
    VALUES(NEW.trip_id,NEW.slug,NEW.title,1,NEW.created_at,NEW.created_at,NEW.actor_id);
  INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(NEW.trip_id,NEW.actor_id,'owner',NEW.created_at);
  INSERT INTO trip_lifecycle(trip_id,start_date,end_date) VALUES(NEW.trip_id,NEW.start_date,NEW.end_date);
  INSERT INTO trip_settings(trip_id) VALUES(NEW.trip_id);
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'trip.create',1,NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m03_trip_settings AFTER INSERT ON m03_commands WHEN NEW.kind='trip_settings'
BEGIN
  UPDATE trips SET title=COALESCE(NEW.title,title),revision=revision+1,updated_at=NEW.created_at,updated_by=NEW.actor_id WHERE id=NEW.trip_id;
  INSERT INTO trip_lifecycle(trip_id,start_date,end_date) VALUES(NEW.trip_id,NEW.start_date,NEW.end_date)
    ON CONFLICT(trip_id) DO UPDATE SET start_date=excluded.start_date,end_date=excluded.end_date;
  INSERT INTO trip_settings(trip_id,budget,currency,time_zone,preferences)
    SELECT NEW.trip_id,json_extract(NEW.payload,'$.budget'),json_extract(NEW.payload,'$.currency'),
      json_extract(NEW.payload,'$.timeZone'),json_extract(NEW.payload,'$.preferences')
    ON CONFLICT(trip_id) DO UPDATE SET budget=excluded.budget,currency=excluded.currency,time_zone=excluded.time_zone,preferences=excluded.preferences;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'trip.settings',(SELECT revision FROM trips WHERE id=NEW.trip_id),NEW.created_at);
  UPDATE m03_commands SET payload=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m03_trip_archive AFTER INSERT ON m03_commands WHEN NEW.kind IN ('trip_archive','trip_restore')
BEGIN
  INSERT INTO trip_lifecycle(trip_id,archived_at) VALUES(NEW.trip_id,CASE WHEN NEW.kind='trip_archive' THEN NEW.created_at ELSE NULL END)
    ON CONFLICT(trip_id) DO UPDATE SET archived_at=excluded.archived_at;
  UPDATE trips SET revision=revision+1,updated_at=NEW.created_at,updated_by=NEW.actor_id WHERE id=NEW.trip_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,CASE WHEN NEW.kind='trip_archive' THEN 'trip.archive' ELSE 'trip.restore' END,
      (SELECT revision FROM trips WHERE id=NEW.trip_id),NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m03_template_create AFTER INSERT ON m03_commands WHEN NEW.kind='template_create'
BEGIN
  INSERT INTO trip_templates(id,owner_id,name,created_at,updated_at) VALUES(NEW.template_id,NEW.actor_id,NEW.title,NEW.created_at,NEW.created_at);
  INSERT INTO template_entries(id,template_id,title,day_offset,sort_order)
    SELECT json_extract(value,'$.id'),NEW.template_id,json_extract(value,'$.title'),json_extract(value,'$.dayOffset'),json_extract(value,'$.sortOrder')
    FROM json_each(NEW.payload);
  INSERT INTO audit_events(id,actor_id,action,created_at) VALUES(lower(hex(randomblob(16))),NEW.actor_id,'template.create',NEW.created_at);
  UPDATE m03_commands SET payload=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m03_template_update AFTER INSERT ON m03_commands WHEN NEW.kind='template_update'
BEGIN
  UPDATE trip_templates SET name=COALESCE(NEW.title,name),updated_at=NEW.created_at WHERE id=NEW.template_id;
  DELETE FROM template_entries WHERE template_id=NEW.template_id AND NEW.payload IS NOT NULL;
  INSERT INTO template_entries(id,template_id,title,day_offset,sort_order)
    SELECT json_extract(value,'$.id'),NEW.template_id,json_extract(value,'$.title'),json_extract(value,'$.dayOffset'),json_extract(value,'$.sortOrder')
    FROM json_each(NEW.payload) WHERE NEW.payload IS NOT NULL;
  INSERT INTO audit_events(id,actor_id,action,created_at) VALUES(lower(hex(randomblob(16))),NEW.actor_id,'template.update',NEW.created_at);
  UPDATE m03_commands SET payload=NULL WHERE id=NEW.id;
END;
CREATE TRIGGER IF NOT EXISTS m03_template_delete AFTER INSERT ON m03_commands WHEN NEW.kind='template_delete'
BEGIN
  DELETE FROM template_entries WHERE template_id=NEW.template_id;
  DELETE FROM trip_templates WHERE id=NEW.template_id;
  INSERT INTO audit_events(id,actor_id,action,created_at) VALUES(lower(hex(randomblob(16))),NEW.actor_id,'template.delete',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m03_template_clone AFTER INSERT ON m03_commands WHEN NEW.kind='template_clone'
BEGIN
  INSERT INTO trips(id,slug,title,revision,created_at,updated_at,updated_by)
    VALUES(NEW.trip_id,NEW.slug,NEW.title,1,NEW.created_at,NEW.created_at,NEW.actor_id);
  INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(NEW.trip_id,NEW.actor_id,'owner',NEW.created_at);
  INSERT INTO trip_lifecycle(trip_id,start_date,end_date) VALUES(NEW.trip_id,NEW.start_date,NEW.end_date);
  INSERT INTO trip_settings(trip_id) VALUES(NEW.trip_id);
  INSERT INTO trip_template_entries(id,trip_id,title,day_offset,sort_order)
    SELECT lower(hex(randomblob(4))) || '-' || lower(hex(randomblob(2))) || '-4' || substr(lower(hex(randomblob(2))),2) || '-8' ||
      substr(lower(hex(randomblob(2))),2) || '-' || lower(hex(randomblob(6))),NEW.trip_id,title,day_offset,sort_order
    FROM template_entries WHERE template_id=NEW.template_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,revision,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'template.clone',1,NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m03_member_add AFTER INSERT ON m03_commands WHEN NEW.kind='member_add'
BEGIN
  INSERT INTO trip_members(trip_id,user_id,role,created_at) VALUES(NEW.trip_id,NEW.target_user_id,NEW.role,NEW.created_at);
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'member.add',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m03_member_change AFTER INSERT ON m03_commands WHEN NEW.kind='member_change'
BEGIN
  UPDATE trip_members SET role=NEW.role WHERE trip_id=NEW.trip_id AND user_id=NEW.target_user_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'member.role',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m03_member_remove AFTER INSERT ON m03_commands WHEN NEW.kind='member_remove'
BEGIN
  DELETE FROM trip_members WHERE trip_id=NEW.trip_id AND user_id=NEW.target_user_id;
  INSERT INTO audit_events(id,actor_id,trip_id,action,created_at)
    VALUES(lower(hex(randomblob(16))),NEW.actor_id,NEW.trip_id,'member.remove',NEW.created_at);
END;
CREATE TRIGGER IF NOT EXISTS m03_trip_rollback BEFORE DELETE ON trips
WHEN EXISTS (SELECT 1 FROM m03_commands WHERE trip_id=OLD.id AND kind='template_clone')
BEGIN
  DELETE FROM trip_members WHERE trip_id=OLD.id;
  DELETE FROM trip_lifecycle WHERE trip_id=OLD.id;
  DELETE FROM trip_settings WHERE trip_id=OLD.id;
  DELETE FROM trip_template_entries WHERE trip_id=OLD.id;
  DELETE FROM m03_commands WHERE trip_id=OLD.id;
END;
INSERT OR IGNORE INTO schema_migrations(version,applied_at) VALUES(3,strftime('%Y-%m-%dT%H:%M:%fZ','now'));
