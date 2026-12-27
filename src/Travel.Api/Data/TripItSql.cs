namespace Travel.Api.Data;

internal static class TripItSql
{
    internal const string State = "SELECT trip_id,owner_id,kind,token,secret,expires_at,generation,binding,session_id FROM tripit_state WHERE id=?";
    internal const string Generation = "SELECT generation FROM tripit_generation WHERE trip_id=? AND owner_id=?";
    internal const string SessionActive = "SELECT id FROM sessions WHERE id=? AND user_id=? AND revoked_at IS NULL AND expires_at>?";
    internal const string SaveState = """
        INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at,generation,binding,session_id)
        SELECT ?,?,?,?,?,?,?,?,?,?,? WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        AND COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=? AND owner_id=?),0)=?
        ON CONFLICT(id) DO UPDATE SET token=excluded.token,secret=excluded.secret,expires_at=excluded.expires_at,created_at=excluded.created_at,
          generation=excluded.generation,binding=excluded.binding,session_id=excluded.session_id
        RETURNING id
        """;
    internal const string Complete = """
        INSERT INTO tripit_callback_commands(id,access_id,trip_id,owner_id,generation,token,secret,expires_at,created_at)
        SELECT ?,?,?,?,?,?,?,?,? WHERE EXISTS(SELECT 1 FROM tripit_state WHERE id=? AND kind='request' AND trip_id=? AND owner_id=? AND generation=? AND expires_at>?)
        AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        AND COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=? AND owner_id=?),0)=?
        AND EXISTS(SELECT 1 FROM sessions WHERE id=(SELECT session_id FROM tripit_state WHERE id=?) AND user_id=? AND revoked_at IS NULL AND expires_at>?)
        RETURNING id
        """;
    internal const string Revoke = """
        WITH command AS (SELECT ? AS id,? AS access_id,? AS trip_id,? AS owner_id,? AS created_at)
        INSERT INTO tripit_revoke_commands(id,access_id,trip_id,owner_id,created_at,token,secret,generation)
        SELECT c.id,c.access_id,c.trip_id,c.owner_id,c.created_at,s.token,s.secret,
          COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=c.trip_id AND owner_id=c.owner_id),0)+1
        FROM command c LEFT JOIN tripit_state s ON s.id=c.access_id AND s.kind='access' AND s.trip_id=c.trip_id AND s.owner_id=c.owner_id
        WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        ON CONFLICT(id) DO UPDATE SET created_at=excluded.created_at,token=excluded.token,secret=excluded.secret,generation=excluded.generation
        RETURNING id,token,secret,generation,id || ':' || generation AS revocation_id
        """;
    internal const string PendingRevocations = "SELECT id,credential_id,token,secret FROM tripit_revocations ORDER BY created_at,id LIMIT 25";
    internal const string PendingOwnerRevocations = "SELECT id,credential_id,token,secret FROM tripit_revocations WHERE credential_id=? ORDER BY created_at,id";
    internal const string SaveRevocation = """
        INSERT INTO tripit_revocations(id,credential_id,token,secret,created_at) VALUES(?,?,?,?,?)
        ON CONFLICT(id) DO NOTHING RETURNING id
        """;
    internal const string FinishRevocation = "DELETE FROM tripit_revocations WHERE id=? RETURNING id";
    internal const string DeleteState = "DELETE FROM tripit_state WHERE id=? RETURNING id";
    internal const string DeleteRequests = """
        DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=? AND owner_id=? AND kind='request'
        AND (generation<? OR expires_at<=?) ORDER BY id LIMIT 25) RETURNING id
        """;
    internal const string DeleteOwnerState = "DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=? AND owner_id=? AND generation<? ORDER BY id LIMIT 25) RETURNING id";
    internal const string DeleteOwnerDrafts = "DELETE FROM tripit_drafts WHERE id IN (SELECT id FROM tripit_drafts WHERE trip_id=? AND owner_id=? AND generation<? ORDER BY id LIMIT 25) RETURNING id";
    internal const string PendingCleanup = "SELECT trip_id,owner_id,generation FROM tripit_cleanup ORDER BY trip_id,owner_id";
    internal const string CleanupOwner = """
        WITH target AS (SELECT ? AS trip_id,? AS owner_id,? AS generation),
        work AS (
          SELECT 'state' AS kind,id FROM tripit_state s JOIN target t ON s.trip_id=t.trip_id AND s.owner_id=t.owner_id AND s.generation<t.generation
            ORDER BY id LIMIT 25
        ), drafts AS (
          SELECT 'draft' AS kind,id FROM tripit_drafts d JOIN target t ON d.trip_id=t.trip_id AND d.owner_id=t.owner_id AND d.generation<t.generation
            ORDER BY id LIMIT 25
        ), selected AS (
          SELECT kind,id FROM work UNION ALL SELECT kind,id FROM drafts
          UNION ALL SELECT 'marker','' WHERE NOT EXISTS(SELECT 1 FROM work) AND NOT EXISTS(SELECT 1 FROM drafts)
        )
        INSERT INTO tripit_cleanup_commands(command_id,id,kind,trip_id,owner_id,generation)
        SELECT t.trip_id || ':' || t.owner_id || ':' || s.kind || ':' || s.id,s.id,s.kind,t.trip_id,t.owner_id,t.generation
        FROM selected s CROSS JOIN target t JOIN tripit_cleanup m ON m.trip_id=t.trip_id AND m.owner_id=t.owner_id AND m.generation=t.generation
        ON CONFLICT(command_id) DO NOTHING
        RETURNING id
        """;
    internal const string Draft = "SELECT payload,generation FROM tripit_drafts WHERE trip_id=? AND owner_id=? AND provider_trip_id=?";
    internal const string DeleteDraft = "DELETE FROM tripit_drafts WHERE trip_id=? AND owner_id=? AND provider_trip_id=? RETURNING id";
    internal const string SaveDraft = """
        INSERT INTO tripit_drafts(id,trip_id,owner_id,provider_trip_id,payload,created_at,updated_at,generation)
        SELECT ?,?,?,?,?,?,?,? WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        AND COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=? AND owner_id=?),0)=?
        ON CONFLICT(trip_id,owner_id,provider_trip_id) DO UPDATE SET payload=excluded.payload,updated_at=excluded.updated_at,generation=excluded.generation
        RETURNING id
        """;
}
