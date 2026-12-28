using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>A paired web device (a phone or browser the web host lets in). Nothing in it is secret.</summary>
/// <param name="Scopes">What the device may do (<c>observe</c>, <c>respond</c>, …), never empty for an active device.</param>
public sealed record WebDevice(
    string Id,
    string Label,
    string PublicKeyJwk,
    string Fingerprint,
    IReadOnlyList<string> Scopes,
    DateTime CreatedAt,
    DateTime LastSeenAt,
    DateTime? RevokedAt,
    string? RevokedReason)
{
    public bool IsActive => RevokedAt is null;
}

/// <summary>
/// The paired-devices table (<c>web_devices</c>, migration 16). The store is the one record of which
/// devices exist and whether each is revoked: the web host reads it on every challenge and every sweep,
/// and the desktop window's Settings writes revocations here too (it then tells a running web host to cut
/// the device's sockets at once). Bounded and self-cleaning: at most <see cref="MaxActiveWebDevices"/>
/// active rows; a device unused for <see cref="WebDeviceIdleExpiry"/> is revoked as <c>expired</c>; a
/// revoked row is deleted <see cref="WebDeviceRevokedRetention"/> later.
/// </summary>
public sealed partial class SessionStore
{
    public const int MaxActiveWebDevices = 20;
    public static readonly TimeSpan WebDeviceIdleExpiry = TimeSpan.FromDays(90);
    public static readonly TimeSpan WebDeviceRevokedRetention = TimeSpan.FromDays(30);

    /// <summary>Adds a device. False (nothing written) when <see cref="MaxActiveWebDevices"/> are already active.</summary>
    public bool AddWebDevice(WebDevice device)
    {
        return InWriteTransaction(transaction =>
        {
            using (var count = _connection.CreateCommand())
            {
                count.Transaction = transaction;
                count.CommandText = "SELECT COUNT(*) FROM web_devices WHERE revoked_at IS NULL";
                if (Convert.ToInt64(count.ExecuteScalar() ?? 0L) >= MaxActiveWebDevices) return false;
            }
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO web_devices (id, label, public_key_jwk, fingerprint, scopes, created_at, last_seen_at, revoked_at, revoked_reason)
                VALUES (@id, @label, @key, @fp, @scopes, @created, @seen, NULL, NULL)
                """;
            cmd.Parameters.AddWithValue("@id", device.Id);
            cmd.Parameters.AddWithValue("@label", device.Label);
            cmd.Parameters.AddWithValue("@key", device.PublicKeyJwk);
            cmd.Parameters.AddWithValue("@fp", device.Fingerprint);
            cmd.Parameters.AddWithValue("@scopes", string.Join(',', device.Scopes));
            cmd.Parameters.AddWithValue("@created", device.CreatedAt.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("@seen", device.LastSeenAt.ToUniversalTime().ToString("o"));
            cmd.ExecuteNonQuery();
            return true;
        });
    }

    public WebDevice? GetWebDevice(string id)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM web_devices WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadWebDevice(reader) : null;
        }
    }

    /// <summary>Every device, active first, newest first. Revoked rows are kept until pruned.</summary>
    public List<WebDevice> ListWebDevices()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM web_devices ORDER BY revoked_at IS NOT NULL, created_at DESC";
            var list = new List<WebDevice>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadWebDevice(reader));
            return list;
        }
    }

    /// <summary>Records that an active device was used now. False for an unknown or revoked device.</summary>
    public bool TouchWebDevice(string id, DateTime now)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE web_devices SET last_seen_at = @now WHERE id = @id AND revoked_at IS NULL";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Replaces an active device's scopes (Settings → Remote access, "Full terminal" on or off). False when it is
    /// unknown or revoked, or <paramref name="scopes"/> is empty — an active device always has at least one.
    /// </summary>
    public bool SetWebDeviceScopes(string id, IReadOnlyList<string> scopes)
    {
        if (scopes.Count == 0) return false;
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE web_devices SET scopes = @scopes WHERE id = @id AND revoked_at IS NULL";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@scopes", string.Join(',', scopes.Distinct(StringComparer.Ordinal)));
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Adds one scope to an active device that has <paramref name="ifItHas"/>, leaving its others as they are at that
    /// moment. False when it has not, is unknown or is revoked; true when it already had <paramref name="scope"/>.
    /// </summary>
    public bool AddWebDeviceScope(string id, string scope, string ifItHas)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                UPDATE web_devices
                SET scopes = CASE WHEN instr(',' || scopes || ',', ',' || @scope || ',') > 0 THEN scopes ELSE scopes || ',' || @scope END
                WHERE id = @id AND revoked_at IS NULL AND instr(',' || scopes || ',', ',' || @has || ',') > 0
                """;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@scope", scope);
            cmd.Parameters.AddWithValue("@has", ifItHas);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Revokes an active device. False when it is unknown or already revoked.</summary>
    /// <remarks>Its push subscription goes in the same transaction: a revoked device is never pushed to.</remarks>
    public bool RevokeWebDevice(string id, DateTime now, string reason = "revoked")
    {
        return InWriteTransaction(transaction =>
        {
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "UPDATE web_devices SET revoked_at = @now, revoked_reason = @reason WHERE id = @id AND revoked_at IS NULL";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
            cmd.Parameters.AddWithValue("@reason", reason);
            var revoked = cmd.ExecuteNonQuery() > 0;
            DeletePushSubscriptionsOfInactive(transaction);
            return revoked;
        });
    }

    /// <summary>
    /// The sweep: revokes (as <c>expired</c>) every active device unused for <see cref="WebDeviceIdleExpiry"/>,
    /// and deletes every row revoked more than <see cref="WebDeviceRevokedRetention"/> ago. Returns the ids it
    /// expired, so a running web host can cut their sockets, and how many rows it deleted.
    /// </summary>
    public (IReadOnlyList<string> Expired, int Deleted) PruneWebDevices(DateTime now)
    {
        return InWriteTransaction(transaction =>
        {
            var idleBefore = (now - WebDeviceIdleExpiry).ToUniversalTime().ToString("o");
            var expired = new List<string>();
            using (var select = _connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT id FROM web_devices WHERE revoked_at IS NULL AND last_seen_at < @before";
                select.Parameters.AddWithValue("@before", idleBefore);
                using var reader = select.ExecuteReader();
                while (reader.Read()) expired.Add(reader.GetString(0));
            }
            using (var update = _connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = "UPDATE web_devices SET revoked_at = @now, revoked_reason = 'expired' WHERE revoked_at IS NULL AND last_seen_at < @before";
                update.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
                update.Parameters.AddWithValue("@before", idleBefore);
                update.ExecuteNonQuery();
            }
            int deleted;
            using (var delete = _connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM web_devices WHERE revoked_at IS NOT NULL AND revoked_at < @before";
                delete.Parameters.AddWithValue("@before", (now - WebDeviceRevokedRetention).ToUniversalTime().ToString("o"));
                deleted = delete.ExecuteNonQuery();
            }
            DeletePushSubscriptionsOfInactive(transaction);
            return ((IReadOnlyList<string>)expired, deleted);
        });
    }

    private static WebDevice ReadWebDevice(SqliteDataReader reader)
    {
        static DateTime Time(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
        var revoked = reader["revoked_at"] as string;
        return new WebDevice(
            (string)reader["id"],
            (string)reader["label"],
            (string)reader["public_key_jwk"],
            (string)reader["fingerprint"],
            ((string)reader["scopes"]).Split(',', StringSplitOptions.RemoveEmptyEntries),
            Time((string)reader["created_at"]),
            Time((string)reader["last_seen_at"]),
            revoked is null ? null : Time(revoked),
            reader["revoked_reason"] as string);
    }
}
