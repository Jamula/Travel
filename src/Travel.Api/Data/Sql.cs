using System.Text.Json;

namespace Travel.Api.Data;

public static class Sql
{
    public const string Health = "SELECT 1 AS ok";
    public const string Session = """
        SELECT s.id, s.user_id, s.csrf_hash, s.expires_at, u.is_owner
        FROM sessions s JOIN users u ON u.id=s.user_id
        WHERE s.token_hash=? AND s.revoked_at IS NULL AND s.expires_at>?
        """;
    public const string PdfLogoutSession = "SELECT revoked_at FROM sessions WHERE id=? AND user_id=?";
    public const string SessionMember = """
        SELECT m.role
        FROM sessions s JOIN trip_members m ON m.user_id=s.user_id
        WHERE s.token_hash=? AND s.revoked_at IS NULL AND s.expires_at>? AND s.user_id=? AND m.trip_id=? AND s.id=?
        """;
    public const string Bootstrap = """
        INSERT INTO auth_commands(id,kind,user_id,trip_id,token_hash,session_hash,session_id,csrf_hash,display_name,role,expires_at,session_expires_at,trip_title,trip_slug,recovery_hash,created_at)
        SELECT ?, 'bootstrap', ?, ?, ?, ?, ?, ?, ?, 'owner', ?, ?, ?, ?, ?, ?
        WHERE NOT EXISTS (SELECT 1 FROM users WHERE is_owner=1)
        RETURNING id, user_id, trip_id, session_id
        """;
    private const string InviteBody = """
        INSERT INTO invites(id,trip_id,created_by,target_user_id,role,token_hash,expires_at,created_at)
        SELECT ?, ?, ?, ?, ?, ?, ?, ?
        WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND (? IS NULL OR EXISTS (SELECT 1 FROM users WHERE id=?))
          AND (? IS NULL OR ?='owner' OR NOT EXISTS (
            SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner'
            AND (SELECT COUNT(*) FROM trip_members WHERE trip_id=? AND role='owner')=1))
          AND (? IS NULL OR (SELECT COUNT(*) FROM invites WHERE trip_id=? AND target_user_id=? AND consumed_at IS NULL AND expires_at>?)<32)
        """;
    public const string Invite = InviteBody + " RETURNING id";
    public const string InviteNonmember = InviteBody + " AND NOT EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?) RETURNING id";
    public const string InviteTarget = "SELECT target_user_id,trip_id,role FROM invites WHERE token_hash=? AND consumed_at IS NULL AND expires_at>?";
    public const string CancelInvite = """
        INSERT INTO invite_cancel_commands(id,invite_id,trip_id,actor_id,created_at)
        SELECT lower(hex(randomblob(16))),?,?,?,? WHERE EXISTS (SELECT 1 FROM invites WHERE id=? AND trip_id=?)
          AND EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
        RETURNING invite_id AS id
        """;
    public const string Redeem = """
        INSERT INTO auth_commands(id,kind,user_id,trip_id,token_hash,session_hash,session_id,csrf_hash,display_name,created_at,session_expires_at)
        SELECT ?, 'redeem', COALESCE(i.target_user_id,?), i.trip_id, i.token_hash, ?, ?, ?, ?, ?, ?
        FROM invites i WHERE i.token_hash=? AND i.consumed_at IS NULL AND i.expires_at>?
          AND (i.target_user_id IS NULL OR i.target_user_id=?)
          AND (i.target_user_id IS NULL OR i.role='owner' OR NOT EXISTS (
            SELECT 1 FROM trip_members m WHERE m.trip_id=i.trip_id AND m.user_id=i.target_user_id AND m.role='owner'
            AND (SELECT COUNT(*) FROM trip_members WHERE trip_id=i.trip_id AND role='owner')=1))
        RETURNING id, user_id, trip_id, session_id
        """;
    public const string RedeemTargeted = """
        INSERT INTO auth_redeem_commands(id,user_id,trip_id,token_hash,session_id,created_at)
        SELECT ?, i.target_user_id, i.trip_id, i.token_hash, ?, ?
        FROM invites i WHERE i.token_hash=? AND i.consumed_at IS NULL AND i.expires_at>?
          AND i.target_user_id IS NOT NULL AND i.target_user_id=?
          AND EXISTS (SELECT 1 FROM sessions s WHERE s.id=? AND s.user_id=i.target_user_id
            AND s.revoked_at IS NULL AND s.expires_at>?)
          AND (i.role='owner' OR NOT EXISTS (
            SELECT 1 FROM trip_members m WHERE m.trip_id=i.trip_id AND m.user_id=i.target_user_id AND m.role='owner'
            AND (SELECT COUNT(*) FROM trip_members WHERE trip_id=i.trip_id AND role='owner')=1))
        RETURNING id,user_id,trip_id,session_id,(SELECT expires_at FROM sessions WHERE id=auth_redeem_commands.session_id) AS expires_at
        """;
    public const string Recovery = """
        INSERT INTO auth_commands(id,kind,user_id,token_hash,session_hash,session_id,csrf_hash,recovery_hash,created_at,session_expires_at,expires_at)
        SELECT ?, 'recovery', r.user_id, r.token_hash, ?, ?, ?, ?, ?, ?, ?
        FROM recovery_tokens r JOIN users u ON u.id=r.user_id AND u.is_owner=1
        WHERE r.token_hash=? AND r.used_at IS NULL AND r.expires_at>?
        RETURNING id, user_id, session_id
        """;
    public const string RotateRecovery = """
        INSERT INTO auth_commands(id,kind,user_id,recovery_hash,created_at,expires_at)
        SELECT ?, 'recovery_rotate', ?, ?, ?, ?
        WHERE EXISTS (SELECT 1 FROM users WHERE id=? AND is_owner=1)
        RETURNING id, user_id
        """;
    public const string RevokeSession = """
        UPDATE sessions SET revoked_at=?,revoked_by=? WHERE id=? AND user_id=? AND revoked_at IS NULL
        RETURNING id
        """;
    public const string RevokeMemberSession = """
        UPDATE sessions SET revoked_at=?,revoked_by=?
        WHERE id=? AND revoked_at IS NULL
          AND EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=sessions.user_id)
        RETURNING id
        """;
    public const string Trips = """
        SELECT t.id, t.slug, t.title, t.revision, m.role, l.archived_at FROM trips t
        JOIN trip_members m ON m.trip_id=t.id LEFT JOIN trip_lifecycle l ON l.trip_id=t.id WHERE m.user_id=? ORDER BY t.slug
        """;
    public const string Memberships = "SELECT trip_id AS id,role FROM trip_members WHERE user_id=? ORDER BY trip_id";
    public const string Trip = """
        SELECT t.id, t.slug, t.title, t.revision, m.role, l.archived_at FROM trips t
        JOIN trip_members m ON m.trip_id=t.id LEFT JOIN trip_lifecycle l ON l.trip_id=t.id WHERE m.user_id=? AND t.id=?
        """;
    public const string Member = "SELECT role FROM trip_members WHERE trip_id=? AND user_id=?";
    public const string PdfMember = "SELECT m.role FROM trip_members m WHERE m.trip_id=? AND m.user_id=?";
    public const string EditTrip = """
        UPDATE trips SET title=?, revision=revision+1, updated_at=?, updated_by=?
        WHERE id=? AND revision=? AND EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role IN ('owner','editor'))
        RETURNING id, slug, title, revision, (SELECT l.archived_at FROM trip_lifecycle l WHERE l.trip_id=trips.id) AS archived_at
        """;
    public const string Members = """
        SELECT u.id AS user_id, u.display_name, m.role FROM trip_members m
        JOIN users u ON u.id=m.user_id WHERE m.trip_id=? ORDER BY u.id
        """;
    public const string ChangeMember = """
        INSERT INTO auth_commands(id,kind,user_id,trip_id,target_user_id,role,created_at)
        SELECT ?, 'member_change', ?, ?, ?, ?, ?
        WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?)
          AND (?='owner' OR NOT EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
            OR (SELECT COUNT(*) FROM trip_members WHERE trip_id=? AND role='owner')>1)
        RETURNING target_user_id AS user_id, role,
          (SELECT role FROM trip_members WHERE trip_id=auth_commands.trip_id AND user_id=auth_commands.target_user_id) AS old_role
        """;
    public const string RemoveMember = """
        INSERT INTO auth_commands(id,kind,user_id,trip_id,target_user_id,created_at)
        SELECT ?, 'member_remove', ?, ?, ?, ?
        WHERE EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
          AND EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=?)
          AND (NOT EXISTS (SELECT 1 FROM trip_members WHERE trip_id=? AND user_id=? AND role='owner')
            OR (SELECT COUNT(*) FROM trip_members WHERE trip_id=? AND role='owner')>1)
        RETURNING target_user_id AS user_id
        """;
    public const string Document = "SELECT object_key FROM documents WHERE trip_id=? AND key=?";
    public const string SaveDocument = """
        INSERT INTO documents(trip_id,key,object_key,created_by,created_at) VALUES (?,?,?,?,?)
        ON CONFLICT(trip_id,key) DO UPDATE SET created_by=excluded.created_by, created_at=excluded.created_at
        RETURNING key
        """;
}

public static class RowExtensions
{
    public static string Text(this JsonElement row, string name) => row.GetProperty(name).GetString() ?? "";
    public static string? OptionalText(this JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;
    public static long Number(this JsonElement row, string name) => row.GetProperty(name).GetInt64();
    public static bool Boolean(this JsonElement row, string name) => row.GetProperty(name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => row.GetProperty(name).GetInt64() != 0
    };
    public static bool RoleChanged(this JsonElement row, string? role) =>
        !row.TryGetProperty("old_role", out var previous) || previous.ValueKind == JsonValueKind.Null || previous.GetString() != role;
}
