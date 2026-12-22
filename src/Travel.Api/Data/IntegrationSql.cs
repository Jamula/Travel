namespace Travel.Api.Data;

public static class IntegrationSql
{
    public const string Trip = "SELECT id FROM trips WHERE id=?";
    public const string Revoked = "SELECT revoked_at FROM integration_credentials WHERE trip_id=? AND provider=? AND credential_id=?";
    public const string Revoke = """
        INSERT INTO integration_credentials(trip_id,kind,provider,credential_id,revoked_at) VALUES(?,?,?,?,?)
        ON CONFLICT(trip_id,provider,credential_id) DO UPDATE SET revoked_at=integration_credentials.revoked_at
        RETURNING revoked_at
        """;
    public const string Event = """
        INSERT INTO integration_events(trip_id,kind,provider,event_id,sequence,occurred_at,subject_id,status,event_hash,attempts)
        SELECT ?,?,?,?,?,?,?,?,?,1 WHERE EXISTS (SELECT 1 FROM trips WHERE id=?)
        ON CONFLICT(trip_id,kind,provider,event_id) DO UPDATE SET attempts=integration_events.attempts+1
        RETURNING event_hash,attempts
        """;
    public const string State = """
        SELECT event_id,sequence,occurred_at,status FROM integration_state
        WHERE trip_id=? AND kind=? AND provider=? AND subject_id=?
        """;
    public const string Fallback = """
        INSERT INTO integration_fallbacks(trip_id,kind,provider,source,checked_at,automatic_sync)
        SELECT ?,?,?,?,?,0 WHERE EXISTS (SELECT 1 FROM trips WHERE id=?)
        ON CONFLICT(trip_id,kind,provider) DO UPDATE SET source=excluded.source,checked_at=excluded.checked_at,automatic_sync=0
        RETURNING source,checked_at,automatic_sync
        """;
    public const string ReadFallback = "SELECT source,checked_at,automatic_sync FROM integration_fallbacks WHERE trip_id=? AND kind=? AND provider=?";
}
