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
        INSERT INTO tripit_revoke_commands(id,access_id,trip_id,owner_id,created_at)
        SELECT ?,?,?,?,? WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        ON CONFLICT(id) DO UPDATE SET created_at=excluded.created_at
        RETURNING id
        """;
    internal const string DeleteState = "DELETE FROM tripit_state WHERE id=? RETURNING id";
    internal const string DeleteRequests = """
        DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=? AND owner_id=? AND kind='request'
        AND (generation<? OR expires_at<=?) ORDER BY id LIMIT 25) RETURNING id
        """;
    internal const string DeleteOwnerState = "DELETE FROM tripit_state WHERE id IN (SELECT id FROM tripit_state WHERE trip_id=? AND owner_id=? AND generation<? ORDER BY id LIMIT 25) RETURNING id";
    internal const string DeleteOwnerDrafts = "DELETE FROM tripit_drafts WHERE id IN (SELECT id FROM tripit_drafts WHERE trip_id=? AND owner_id=? AND generation<? ORDER BY id LIMIT 25) RETURNING id";
    internal const string PendingCleanup = "SELECT NULL AS trip_id,NULL AS owner_id,0 AS generation WHERE 0";
    internal const string CleanupOwner = "DELETE FROM tripit_state WHERE 0 AND trip_id=? AND owner_id=? AND generation<? RETURNING id";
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
