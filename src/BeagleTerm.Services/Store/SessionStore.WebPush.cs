using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>
/// A paired device's Web Push subscription (W6). <see cref="Endpoint"/> is the push service's URL for that browser,
/// and <see cref="P256dh"/> / <see cref="Auth"/> are the keys a message to it is encrypted to (RFC 8291) — the
/// endpoint and auth secret are never logged. <see cref="VapidKeyId"/> names the web host key it was made under: a
/// subscription made under another key is stale and is not sent to.
/// </summary>
public sealed record WebPushSubscription(
    string DeviceId,
    string Endpoint,
    string P256dh,
    string Auth,
    string VapidKeyId,
    bool IncludeName,
    DateTime CreatedAt,
    DateTime? LastOkAt,
    int Failures,
    int? LastStatus,
    DateTime? LastFailedAt)
{
    /// <summary>What Settings shows: <c>subscribed</c>, or <c>failing</c> after a send that did not land.</summary>
    public string State => Failures > 0 ? "failing" : "subscribed";
}

/// <summary>
/// <c>web_push_subscriptions</c> (migration 17): one row per paired device at most, so the table is bounded by the
/// device table (<see cref="MaxActiveWebDevices"/>). Self-cleaning: a row goes with its device (revoke and expiry,
/// in the same transaction as the device row), when its device unsubscribes, and when the push service answers
/// 404/410 (the subscription is gone at the browser).
/// </summary>
public sealed partial class SessionStore
{
    /// <summary>
    /// Records a device's subscription, replacing the one it had. False when the device is not active (nothing
    /// written): a revoked device can never be subscribed.
    /// </summary>
    public bool PutWebPushSubscription(WebPushSubscription s)
    {
        return InWriteTransaction(transaction =>
        {
            using (var active = _connection.CreateCommand())
            {
                active.Transaction = transaction;
                active.CommandText = "SELECT COUNT(*) FROM web_devices WHERE id = @id AND revoked_at IS NULL";
                active.Parameters.AddWithValue("@id", s.DeviceId);
                if (Convert.ToInt64(active.ExecuteScalar() ?? 0L) == 0) return false;
            }
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO web_push_subscriptions (device_id, endpoint, p256dh, auth, vapid_key_id, include_name, created_at, last_ok_at, failures, last_status, last_failed_at)
                VALUES (@id, @endpoint, @p256dh, @auth, @key, @name, @created, NULL, 0, NULL, NULL)
                ON CONFLICT(device_id) DO UPDATE SET endpoint = excluded.endpoint, p256dh = excluded.p256dh, auth = excluded.auth,
                    vapid_key_id = excluded.vapid_key_id, include_name = excluded.include_name, created_at = excluded.created_at,
                    last_ok_at = NULL, failures = 0, last_status = NULL, last_failed_at = NULL
                """;
            cmd.Parameters.AddWithValue("@id", s.DeviceId);
            cmd.Parameters.AddWithValue("@endpoint", s.Endpoint);
            cmd.Parameters.AddWithValue("@p256dh", s.P256dh);
            cmd.Parameters.AddWithValue("@auth", s.Auth);
            cmd.Parameters.AddWithValue("@key", s.VapidKeyId);
            cmd.Parameters.AddWithValue("@name", s.IncludeName ? 1 : 0);
            cmd.Parameters.AddWithValue("@created", s.CreatedAt.ToUniversalTime().ToString("o"));
            cmd.ExecuteNonQuery();
            return true;
        });
    }

    public WebPushSubscription? GetWebPushSubscription(string deviceId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM web_push_subscriptions WHERE device_id = @id";
            cmd.Parameters.AddWithValue("@id", deviceId);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadWebPushSubscription(reader) : null;
        }
    }

    /// <summary>Every subscription of an active device.</summary>
    public List<WebPushSubscription> ListWebPushSubscriptions()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT s.* FROM web_push_subscriptions s JOIN web_devices d ON d.id = s.device_id
                WHERE d.revoked_at IS NULL ORDER BY s.created_at
                """;
            using var reader = cmd.ExecuteReader();
            var list = new List<WebPushSubscription>();
            while (reader.Read()) list.Add(ReadWebPushSubscription(reader));
            return list;
        }
    }

    /// <summary>The device's opt-in to show the terminal's name in a notification. False when it has no subscription.</summary>
    public bool SetWebPushIncludeName(string deviceId, bool includeName)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE web_push_subscriptions SET include_name = @name WHERE device_id = @id";
            cmd.Parameters.AddWithValue("@id", deviceId);
            cmd.Parameters.AddWithValue("@name", includeName ? 1 : 0);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Deletes a device's subscription. With <paramref name="endpoint"/>, only while it still names that endpoint
    /// (a 404/410 for an endpoint the device has since replaced does not delete the new one).
    /// </summary>
    public bool DeleteWebPushSubscription(string deviceId, string? endpoint = null)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = endpoint is null
                ? "DELETE FROM web_push_subscriptions WHERE device_id = @id"
                : "DELETE FROM web_push_subscriptions WHERE device_id = @id AND endpoint = @endpoint";
            cmd.Parameters.AddWithValue("@id", deviceId);
            if (endpoint is not null) cmd.Parameters.AddWithValue("@endpoint", endpoint);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Records how a send to a subscription went: a success clears its failures, a failure counts one.</summary>
    public void RecordWebPushResult(string deviceId, string endpoint, bool ok, int? status, DateTime now)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = ok
                ? "UPDATE web_push_subscriptions SET last_ok_at = @now, failures = 0, last_status = @status WHERE device_id = @id AND endpoint = @endpoint"
                : "UPDATE web_push_subscriptions SET last_failed_at = @now, failures = MIN(failures + 1, 1000000), last_status = @status WHERE device_id = @id AND endpoint = @endpoint";
            cmd.Parameters.AddWithValue("@id", deviceId);
            cmd.Parameters.AddWithValue("@endpoint", endpoint);
            cmd.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("@status", (object?)status ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// A subscription (and a WebAuthn credential) whose device is revoked or gone is deleted (revoke and the expiry
    /// sweep call this): a revoked device is never pushed to, and its authenticator approves nothing.
    /// </summary>
    private void DeletePushSubscriptionsOfInactive(SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM web_push_subscriptions WHERE device_id NOT IN (SELECT id FROM web_devices WHERE revoked_at IS NULL);
            DELETE FROM web_device_credentials WHERE device_id NOT IN (SELECT id FROM web_devices WHERE revoked_at IS NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    private static WebPushSubscription ReadWebPushSubscription(SqliteDataReader reader)
    {
        static DateTime Time(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
        static DateTime? Maybe(object v) => v is string s ? Time(s) : null;
        return new WebPushSubscription(
            (string)reader["device_id"],
            (string)reader["endpoint"],
            (string)reader["p256dh"],
            (string)reader["auth"],
            (string)reader["vapid_key_id"],
            Convert.ToInt64(reader["include_name"]) != 0,
            Time((string)reader["created_at"]),
            Maybe(reader["last_ok_at"]),
            Convert.ToInt32(reader["failures"]),
            reader["last_status"] is long st ? (int)st : null,
            Maybe(reader["last_failed_at"]));
    }
}
