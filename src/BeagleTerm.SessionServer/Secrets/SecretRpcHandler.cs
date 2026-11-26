using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// <c>secret.*</c> (docs/design/secrets/SPEC.md). Two halves, one per role a daemon can play:
/// <list type="bullet">
/// <item><b>The vault</b> — only the local daemon has one: <c>secret.list</c>, <c>secret.put</c>,
/// <c>secret.update</c>, <c>secret.delete</c>, and <c>secret.leasesFor</c>, the one method a value
/// leaves the vault by (to the GUI backend, which lends it on to a remote host's daemon). A daemon
/// without a vault answers these with <c>reason: "no-vault"</c>.</item>
/// <item><b>The lease cache</b> — every daemon: <c>secret.lease</c> takes values in memory,
/// <c>secret.revoke</c> forgets them, <c>secret.status</c> says what is held (names, never values).</item>
/// </list>
/// No reply and no log line ever carries a value. Errors name the field, never echo the input.
/// </summary>
internal sealed class SecretRpcHandler : RpcHandlerBase
{
    /// <summary>How long a lease lives without renewal (SPEC §5.2). The broker renews well inside it.</summary>
    internal static readonly TimeSpan DefaultLeaseLifetime = TimeSpan.FromHours(12);

    /// <summary>The longest lease a caller may ask for.</summary>
    internal static readonly TimeSpan MaxLeaseLifetime = TimeSpan.FromDays(7);

    private readonly SecretVault? _vault;
    private readonly SecretLeaseCache _cache;
    private readonly TimeProvider _time;
    private readonly string? _vaultProblem;

    public SecretRpcHandler(SecretVault? vault, SecretLeaseCache cache, TimeProvider? time = null, string? vaultProblem = null)
    {
        _vault = vault;
        _cache = cache;
        _time = time ?? TimeProvider.System;
        _vaultProblem = vaultProblem;

        Register("secret.list", HandleList);
        Register("secret.put", HandlePut);
        Register("secret.update", HandleUpdate);
        Register("secret.delete", HandleDelete);
        Register("secret.leasesFor", HandleLeasesFor);
        Register("secret.lease", HandleLease);
        Register("secret.revoke", HandleRevoke);
        Register("secret.status", HandleStatus);

        // The local daemon is a host like any other: its own terminals get what is allowed on `local`,
        // now and after every change this handler makes (it is the vault's only writer).
        LendToSelf();
    }

    /// <summary>
    /// Opens the local daemon's vault, or explains why it could not (the daemon still runs; Settings
    /// says the vault is unavailable rather than the app refusing to start over it).
    /// </summary>
    internal static (SecretVault? Vault, string? Problem) TryOpen(string directory, ISecretKeyProtector protector)
    {
        try
        {
            return (SecretVault.Open(directory, protector), null);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"[secrets] vault could not be opened: {ex.GetType().Name}");
            return (null, "The secrets vault could not be opened on this computer");
        }
    }

    private void LendToSelf()
    {
        if (_vault is null) return;
        try
        {
            _cache.Lease(_vault.LeasesFor(SecretPolicy.LocalConnectionKey, DateTimeOffset.MaxValue), replace: true);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"[secrets] could not lend to the local host: {ex.GetType().Name}");
        }
    }

    // --- The vault ------------------------------------------------------------------------------

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        await client.ReplyAsync(request, new
        {
            protection = vault.Protector.Kind,
            osProtected = vault.Protector.IsOsProtected,
            secrets = vault.List().Select(Describe),
        }, ct);
    }

    private async Task HandlePut(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        var name = request.GetStringParam("name");
        var value = request.GetStringParam("value");
        if (name is null || value is null)
        {
            await BadAsync(client, request, "name and value are required", ct);
            return;
        }
        try
        {
            var meta = vault.Put(name, value, request.GetStringParam("envName"), request.GetStringParam("description"),
                request.GetStringParam("delivery"), StringList(request, "scopes"));
            LendToSelf();
            await client.ReplyAsync(request, new { secret = Describe(meta) }, ct);
        }
        catch (ArgumentException ex)
        {
            await BadAsync(client, request, ex.Message, ct);
        }
    }

    private async Task HandleUpdate(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        if (request.GetStringParam("name") is not { } name)
        {
            await BadAsync(client, request, "name is required", ct);
            return;
        }
        try
        {
            var meta = vault.Update(name, request.GetStringParam("envName"), request.GetStringParam("description"),
                request.GetStringParam("delivery"), StringList(request, "scopes"));
            if (meta is null)
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such secret", new { reason = "not-found" }, ct);
            else
            {
                LendToSelf();
                await client.ReplyAsync(request, new { secret = Describe(meta) }, ct);
            }
        }
        catch (ArgumentException ex)
        {
            await BadAsync(client, request, ex.Message, ct);
        }
    }

    private async Task HandleDelete(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        if (request.GetStringParam("name") is not { } name)
        {
            await BadAsync(client, request, "name is required", ct);
            return;
        }
        var deleted = vault.Delete(name);
        if (deleted) LendToSelf();
        await client.ReplyAsync(request, new { deleted }, ct);
    }

    /// <summary>
    /// The secrets a host may have, with their values, as leases. Asked by the GUI backend for a
    /// remote host it is connected to; the answer goes down that host's bridge as <c>secret.lease</c>.
    /// </summary>
    private async Task HandleLeasesFor(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        if (request.GetStringParam("connectionKey") is not { Length: > 0 and <= 512 } key)
        {
            await BadAsync(client, request, "connectionKey is required", ct);
            return;
        }
        var expiresAt = _time.GetUtcNow() + LeaseLifetime(request);
        var leases = vault.LeasesFor(key, expiresAt);
        ServerLog.Log($"[secrets] lent {leases.Count} secret(s) for {key}");
        await client.ReplyAsync(request, new { leases = leases.Select(WireLease) }, ct);
    }

    // --- The lease cache ------------------------------------------------------------------------

    private async Task HandleLease(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.GetParam("leases") is not { ValueKind: JsonValueKind.Array } array)
        {
            await BadAsync(client, request, "leases is required", ct);
            return;
        }
        var leases = new List<SecretLease>();
        var now = _time.GetUtcNow();
        foreach (var el in array.EnumerateArray())
        {
            var lease = ParseLease(el, now);
            if (lease is null)
            {
                await BadAsync(client, request, "a lease is malformed", ct);
                return;
            }
            leases.Add(lease);
        }
        var replace = request.GetParam("replace") is { ValueKind: JsonValueKind.True };
        _cache.Lease(leases, replace);
        ServerLog.Log($"[secrets] holding {leases.Count} leased secret(s){(replace ? " (replaced)" : "")}");
        await client.ReplyAsync(request, new { held = _cache.Snapshot().Count }, ct);
    }

    private async Task HandleRevoke(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var all = request.GetParam("all") is { ValueKind: JsonValueKind.True };
        var names = StringList(request, "names");
        if (!all && names is null)
        {
            await BadAsync(client, request, "names or all is required", ct);
            return;
        }
        var removed = _cache.Revoke(all ? null : names);
        ServerLog.Log($"[secrets] revoked {removed} secret(s)");
        await client.ReplyAsync(request, new { revoked = removed }, ct);
    }

    private async Task HandleStatus(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        await client.ReplyAsync(request, new
        {
            hasVault = _vault is not null,
            held = _cache.Snapshot().Select(l => new
            {
                name = l.Name,
                envName = l.EnvName,
                delivery = l.Delivery,
                expiresAt = l.ExpiresAt == DateTimeOffset.MaxValue ? (DateTimeOffset?)null : l.ExpiresAt,
            }),
        }, ct);
    }

    // --- Shapes ---------------------------------------------------------------------------------

    private static object Describe(SecretMetadata m) => new
    {
        name = m.Name,
        envName = m.EnvName,
        description = m.Description,
        delivery = m.Delivery,
        scopes = m.Scopes,
        createdAt = m.CreatedAt,
        updatedAt = m.UpdatedAt,
        rotatedAt = m.RotatedAt,
        lastUsed = m.LastUsed,
        // Whether output redaction can cover it (SPEC §7.1) — the UI warns when it cannot.
        redacted = m.ValueLength >= SecretRules.MinRedactedLength,
    };

    private static object WireLease(SecretLease l) => new
    {
        name = l.Name,
        envName = l.EnvName,
        value = l.Value,
        delivery = l.Delivery,
        expiresAt = l.ExpiresAt,
    };

    private static SecretLease? ParseLease(JsonElement el, DateTimeOffset now)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        string? Str(string n) => el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var name = Str("name");
        var envName = Str("envName") ?? name;
        var value = Str("value");
        var delivery = Str("delivery") ?? SecretDelivery.Auto;
        if (!SecretRules.IsValidName(name) || !SecretRules.IsValidName(envName)
            || SecretRules.ValueProblem(value) is not null || !SecretDelivery.IsValid(delivery))
            return null;
        var expiresAt = now + DefaultLeaseLifetime;
        if (el.TryGetProperty("expiresAt", out var exp) && exp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(exp.GetString(), out var parsed))
            expiresAt = parsed;
        // A lease never outlives the cap, whatever the sender asked for: an unrenewed host forgets.
        if (expiresAt > now + MaxLeaseLifetime) expiresAt = now + MaxLeaseLifetime;
        if (expiresAt <= now) return null;
        return new SecretLease(name!, envName!, value!, delivery, expiresAt);
    }

    private static TimeSpan LeaseLifetime(JsonRpcRequest request)
    {
        var seconds = GetIntParam(request, "leaseSeconds");
        if (seconds is null or <= 0) return DefaultLeaseLifetime;
        var asked = TimeSpan.FromSeconds(seconds.Value);
        return asked > MaxLeaseLifetime ? MaxLeaseLifetime : asked;
    }

    private static IReadOnlyList<string>? StringList(JsonRpcRequest request, string name)
    {
        if (request.GetParam(name) is not { ValueKind: JsonValueKind.Array } array) return null;
        var list = new List<string>();
        foreach (var el in array.EnumerateArray())
            if (el.ValueKind == JsonValueKind.String && el.GetString() is { } s) list.Add(s);
        return list;
    }

    private async Task<SecretVault?> NoVaultAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_vault is not null) return _vault;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            _vaultProblem ?? "This session server keeps no secrets vault", new { reason = "no-vault" }, ct);
        return null;
    }

    private static Task BadAsync(ServerClient client, JsonRpcRequest request, string message, CancellationToken ct)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason = "bad-request" }, ct);
}
