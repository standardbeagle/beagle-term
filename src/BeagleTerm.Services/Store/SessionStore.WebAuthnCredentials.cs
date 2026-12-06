using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>
/// A paired device's WebAuthn credential: the platform authenticator (Face ID, a fingerprint) its user registered so
/// a consent card can be approved from the phone. Public material only. <see cref="CredentialId"/> and
/// <see cref="PublicKeyCose"/> are base64url; the credential id is never logged.
/// </summary>
public sealed record WebDeviceCredential(
    string DeviceId,
    string CredentialId,
    string PublicKeyCose,
    int Alg,
    string RpId,
    long SignCount,
    DateTime CreatedAt,
    DateTime? LastUsedAt);

/// <summary>
/// <c>web_device_credentials</c> (migration 18): at most one row per paired device, so the table is bounded by the
/// device table (<see cref="MaxActiveWebDevices"/>). A re-registration replaces the row; it goes with its device
/// (revoke and expiry, in the same transaction as the device row).
/// </summary>
public sealed partial class SessionStore
{
    /// <summary>Records a device's credential, replacing any it had. False (nothing written) when the device is not active.</summary>
    public bool PutWebDeviceCredential(WebDeviceCredential c)
    {
        return InWriteTransaction(transaction =>
        {
            using (var active = _connection.CreateCommand())
            {
                active.Transaction = transaction;
                active.CommandText = "SELECT COUNT(*) FROM web_devices WHERE id = @id AND revoked_at IS NULL";
                active.Parameters.AddWithValue("@id", c.DeviceId);
                if (Convert.ToInt64(active.ExecuteScalar() ?? 0L) == 0) return false;
            }
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO web_device_credentials (device_id, credential_id, public_key_cose, alg, rp_id, sign_count, created_at, last_used_at)
                VALUES (@id, @cred, @key, @alg, @rp, @count, @created, NULL)
                ON CONFLICT(device_id) DO UPDATE SET credential_id = excluded.credential_id, public_key_cose = excluded.public_key_cose,
                    alg = excluded.alg, rp_id = excluded.rp_id, sign_count = excluded.sign_count, created_at = excluded.created_at,
                    last_used_at = NULL
                """;
            cmd.Parameters.AddWithValue("@id", c.DeviceId);
            cmd.Parameters.AddWithValue("@cred", c.CredentialId);
            cmd.Parameters.AddWithValue("@key", c.PublicKeyCose);
            cmd.Parameters.AddWithValue("@alg", c.Alg);
            cmd.Parameters.AddWithValue("@rp", c.RpId);
            cmd.Parameters.AddWithValue("@count", c.SignCount);
            cmd.Parameters.AddWithValue("@created", c.CreatedAt.ToUniversalTime().ToString("o"));
            cmd.ExecuteNonQuery();
            return true;
        });
    }

    /// <summary>The credential of an ACTIVE device, or null.</summary>
    public WebDeviceCredential? GetWebDeviceCredential(string deviceId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT c.* FROM web_device_credentials c JOIN web_devices d ON d.id = c.device_id
                WHERE c.device_id = @id AND d.revoked_at IS NULL
                """;
            cmd.Parameters.AddWithValue("@id", deviceId);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadWebDeviceCredential(reader) : null;
        }
    }

    /// <summary>
    /// Advances a credential's signature counter after a verified assertion, only from the value it was checked against
    /// (compare-and-set): two assertions verified at once cannot both land, so a replayed counter is refused. False when
    /// the row moved on, or is gone.
    /// </summary>
    public bool AdvanceWebDeviceCredential(string deviceId, string credentialId, long expected, long next, DateTime now)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                UPDATE web_device_credentials SET sign_count = @next, last_used_at = @now
                WHERE device_id = @id AND credential_id = @cred AND sign_count = @expected
                """;
            cmd.Parameters.AddWithValue("@id", deviceId);
            cmd.Parameters.AddWithValue("@cred", credentialId);
            cmd.Parameters.AddWithValue("@expected", expected);
            cmd.Parameters.AddWithValue("@next", next);
            cmd.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Removes a device's credential (the phone forgets its Face ID). False when it had none.</summary>
    public bool DeleteWebDeviceCredential(string deviceId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM web_device_credentials WHERE device_id = @id";
            cmd.Parameters.AddWithValue("@id", deviceId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    private static WebDeviceCredential ReadWebDeviceCredential(SqliteDataReader reader)
    {
        static DateTime Time(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
        return new WebDeviceCredential(
            (string)reader["device_id"],
            (string)reader["credential_id"],
            (string)reader["public_key_cose"],
            Convert.ToInt32(reader["alg"]),
            (string)reader["rp_id"],
            Convert.ToInt64(reader["sign_count"]),
            Time((string)reader["created_at"]),
            reader["last_used_at"] is string used ? Time(used) : null);
    }
}
