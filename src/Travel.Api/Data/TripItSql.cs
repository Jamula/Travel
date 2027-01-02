namespace Travel.Api.Data;

internal static class TripItSql
{
    internal const string OwnerRole = "SELECT m.role FROM trip_members m WHERE m.trip_id=? AND m.user_id=?";
    internal const string State = """
        WITH target AS (SELECT ? AS id)
        SELECT s.trip_id,s.owner_id,s.kind,s.token,s.secret,s.expires_at,s.generation,s.binding,s.session_id,NULL AS credential_id
        FROM tripit_state s JOIN target t ON s.id=t.id
        UNION ALL SELECT c.trip_id,c.owner_id,'callback',NULL,NULL,NULL,c.generation,NULL,NULL,c.credential_id
        FROM tripit_callback_commands c JOIN target t ON c.id=t.id
        WHERE NOT EXISTS(SELECT 1 FROM tripit_state s WHERE s.id=t.id)
        """;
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
        INSERT INTO tripit_callback_commands(id,access_id,trip_id,owner_id,generation,token,secret,expires_at,created_at,credential_id)
        SELECT ?,?,?,?,?,?,?,?,?,? WHERE EXISTS(SELECT 1 FROM tripit_state WHERE id=? AND kind='request' AND trip_id=? AND owner_id=? AND generation=? AND expires_at>?)
        AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        AND COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=? AND owner_id=?),0)=?
        AND EXISTS(SELECT 1 FROM sessions WHERE id=(SELECT session_id FROM tripit_state WHERE id=?) AND user_id=? AND revoked_at IS NULL AND expires_at>?)
        AND NOT EXISTS(SELECT 1 FROM tripit_revocations WHERE id=?)
        ON CONFLICT(id) DO NOTHING RETURNING id
        """;
    internal const string Revoke = """
        WITH command AS (SELECT ? AS id,? AS access_id,? AS trip_id,? AS owner_id,? AS created_at)
        INSERT INTO tripit_revoke_commands(id,access_id,trip_id,owner_id,created_at,token,secret,generation,credential_id)
        SELECT c.id,c.access_id,c.trip_id,c.owner_id,c.created_at,s.token,s.secret,
          COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=c.trip_id AND owner_id=c.owner_id),0)+1,s.credential_id
        FROM command c LEFT JOIN tripit_state s ON s.id=c.access_id AND s.kind='access' AND s.trip_id=c.trip_id AND s.owner_id=c.owner_id
        WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        ON CONFLICT(id) DO UPDATE SET created_at=excluded.created_at,token=excluded.token,secret=excluded.secret,generation=excluded.generation,credential_id=excluded.credential_id
        RETURNING id,token,secret,generation,COALESCE(credential_id,id || ':' || generation) AS revocation_id
        """;
    internal const string PendingRevocations = """
        SELECT id,credential_id,token,secret,attempts,retry_at FROM tripit_revocations
        WHERE deferred=0 OR retry_at IS NULL OR retry_at<=strftime('%Y-%m-%dT%H:%M:%fZ','now')
        ORDER BY attempts,COALESCE(retry_at,created_at),id LIMIT 25
        """;
    internal const string PendingOwnerRevocations = """
        WITH target AS (SELECT ? AS credential_id)
        SELECT r.id,r.credential_id,r.token,r.secret,r.attempts,r.retry_at FROM tripit_revocations r CROSS JOIN target
        WHERE r.credential_id=target.credential_id OR target.credential_id='*' ORDER BY r.created_at,r.id
        LIMIT (SELECT CASE WHEN credential_id='*' THEN 25 ELSE -1 END FROM target)
        """;
    internal const string SaveRevocation = """
        WITH command AS (SELECT ? AS id,? AS credential_id,? AS token,? AS secret,? AS created_at)
        INSERT INTO tripit_revocations(id,credential_id,token,secret,created_at)
        SELECT id,credential_id,token,secret,created_at FROM command WHERE created_at NOT IN ('retry','defer')
        UNION ALL SELECT r.id,r.credential_id,r.token,r.secret,c.created_at FROM tripit_revocations r JOIN command c ON r.id=c.id
          WHERE c.created_at IN ('retry','defer')
        ON CONFLICT(id) DO UPDATE SET attempts=attempts+(excluded.created_at='retry'),
          retry_at=strftime('%Y-%m-%dT%H:%M:%fZ','now','+' || min(900,30 * (1 << min(attempts,5))) || ' seconds'),
          deferred=CASE WHEN excluded.created_at='defer' THEN 1 ELSE deferred END
        WHERE excluded.created_at IN ('retry','defer') RETURNING id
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
    internal const string DeleteDraft = """
        DELETE FROM tripit_drafts WHERE trip_id=? AND owner_id=? AND provider_trip_id=? AND generation=?
        AND EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        AND COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=? AND owner_id=?),0)=?
        RETURNING id
        """;
    internal const string SaveDraft = """
        INSERT INTO tripit_drafts(id,trip_id,owner_id,provider_trip_id,payload,created_at,updated_at,generation)
        SELECT ?,?,?,?,?,?,?,? WHERE EXISTS(SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        AND COALESCE((SELECT generation FROM tripit_generation WHERE trip_id=? AND owner_id=?),0)=?
        AND EXISTS(SELECT 1 FROM tripit_state WHERE id=? AND kind='access' AND token=?)
        ON CONFLICT(trip_id,owner_id,provider_trip_id) DO UPDATE SET payload=excluded.payload,updated_at=excluded.updated_at,generation=excluded.generation
        RETURNING id
        """;

    internal static string CredentialId(string token, string secret) =>
        "tripit:credential:" + TokenService.Hash(token + ":" + secret);
}
