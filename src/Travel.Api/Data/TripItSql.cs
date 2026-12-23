namespace Travel.Api.Data;

internal static class TripItSql
{
    internal const string State = "SELECT trip_id,owner_id,kind,token,secret,expires_at FROM tripit_state WHERE id=?";
    internal const string SaveState = """
        INSERT INTO tripit_state(id,trip_id,owner_id,kind,token,secret,expires_at,created_at) VALUES(?,?,?,?,?,?,?,?)
        ON CONFLICT(id) DO UPDATE SET token=excluded.token,secret=excluded.secret,expires_at=excluded.expires_at,created_at=excluded.created_at
        RETURNING id
        """;
    internal const string DeleteState = "DELETE FROM tripit_state WHERE id=? RETURNING id";
    internal const string DeleteRequests = "DELETE FROM tripit_state WHERE trip_id=? AND owner_id=? AND kind='request' AND (?=1 OR expires_at<=?) RETURNING id";
    internal const string Draft = "SELECT payload FROM tripit_drafts WHERE trip_id=? AND owner_id=? AND provider_trip_id=?";
    internal const string DeleteDraft = "DELETE FROM tripit_drafts WHERE trip_id=? AND owner_id=? AND provider_trip_id=? RETURNING id";
    internal const string SaveDraft = """
        INSERT INTO tripit_drafts(id,trip_id,owner_id,provider_trip_id,payload,created_at,updated_at) VALUES(?,?,?,?,?,?,?)
        ON CONFLICT(trip_id,owner_id,provider_trip_id) DO UPDATE SET payload=excluded.payload,updated_at=excluded.updated_at
        RETURNING id
        """;
}
