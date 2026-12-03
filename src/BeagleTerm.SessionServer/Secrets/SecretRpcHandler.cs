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
/// <c>secret.revoke</c> forgets them, <c>secret.status</c> says what is held (names, never values),
/// and <c>secret.resolve</c> hands held values to a program on this host that asks by name
/// (<c>beaglectl secret run</c> — SPEC §5.3 on-request delivery).</item>
/// </list>
/// Only <c>secret.leasesFor</c> and <c>secret.resolve</c> reply with values; no log line ever carries
/// one. Errors name the field, never echo the input. The daemon socket is owner-only, so a caller of
/// either is a process of this user — the boundary SPEC §4.1 states, not a new one.
/// </summary>
internal sealed partial class SecretRpcHandler : RpcHandlerBase
{
    /// <summary>How long a lease lives without renewal (SPEC §5.2). The broker renews well inside it.</summary>
    internal static readonly TimeSpan DefaultLeaseLifetime = TimeSpan.FromHours(12);

    /// <summary>The longest lease a caller may ask for.</summary>
    internal static readonly TimeSpan MaxLeaseLifetime = TimeSpan.FromDays(7);

    private readonly SecretVault? _vault;

    /// <summary>
    /// A secret's value for a credential this daemon presents itself (<see cref="SecretVault.CredentialValue"/>);
    /// null with no vault (a test daemon), no such secret, or no explicit scope for any of the keys.
    /// </summary>
    internal string? CredentialValue(string name, IReadOnlyList<string> connectionKeys) =>
        _vault?.CredentialValue(name, connectionKeys);
    private readonly SecretLeaseCache _cache;
    private readonly TimeProvider _time;
    private readonly string? _vaultProblem;
    private readonly SecretUsage _usage;

    public SecretRpcHandler(SecretVault? vault, SecretLeaseCache cache, TimeProvider? time = null, string? vaultProblem = null,
        SecretUsage? usage = null, System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>? clients = null)
    {
        _clients = clients;
        _vault = vault;
        _usage = usage ?? SecretUsage.Process;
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
        Register("secret.resolve", HandleResolve);
        Register("secret.usage", HandleUsage);
        RegisterStore();

        // Get-BeagleSecret in this daemon's session runspaces reads the process-wide cache — the one
        // the PTY environment and the command bar's redaction read (a test's private cache is not it).
        if (ReferenceEquals(cache, SecretLeaseCache.Process)) InstallRunspaceLookup(cache);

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

    internal static void InstallRunspaceLookup(SecretLeaseCache cache)
    {
        BeagleTerm.PowerShell.Secrets.SecretService.Resolver = name =>
        {
            var held = cache.Snapshot();
            var lease = held.FirstOrDefault(l => l.Name == name) ?? held.FirstOrDefault(l => l.EnvName == name);
            return lease is null ? null : (lease.Name, lease.EnvName, lease.Value);
        };
        BeagleTerm.PowerShell.Secrets.SecretService.Lister = () =>
            [.. cache.Snapshot().OrderBy(l => l.Name, StringComparer.Ordinal).Select(l => (l.Name, l.EnvName, l.Delivery))];
        // The session runspaces' own view (SPEC §5.4): $KEY / $env:KEY / the secret: drive.
        BeagleTerm.PowerShell.SessionSecretSource.Current = () =>
        {
            var (version, held) = cache.VersionedSnapshot();
            return (version, [.. held.Select(l => new BeagleTerm.PowerShell.HeldSessionSecret(
                l.Name, l.EnvName, l.Value, l.Delivery == SecretDelivery.Auto))]);
        };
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
        var grants = vault.GrantsFor(key, expiresAt);
        ServerLog.Log($"[secrets] lent {grants.Count} secret(s) for {key}");
        // byWildcard: covered only by hosts:*, so the GUI asks before lending it (SPEC §6.2).
        // secret.lease ignores the field; a host never sees it.
        await client.ReplyAsync(request, new
        {
            leases = grants.Select(g => g.ByWildcardOnly ? WireGrant(g.Lease) : WireLease(g.Lease)),
        }, ct);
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

    /// <summary>
    /// The values this daemon holds for the named secrets (every held one when none is named), by
    /// lease, whatever their delivery — this is how an <c>on-request</c> secret is used, and how a
    /// terminal started before a secret was added gets it. Names it does not hold are listed in
    /// <c>missing</c>, never guessed at.
    /// </summary>
    private async Task HandleResolve(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var names = StringList(request, "names");
        var (chosen, missing) = names is null || names.Count == 0
            ? (_cache.Snapshot(), Array.Empty<string>())
            : _cache.Resolve(names);
        ServerLog.Log($"[secrets] resolved {chosen.Count} secret(s) for a local caller ({missing.Count} not held)");
        await client.ReplyAsync(request, new
        {
            values = chosen.Select(l => new { name = l.Name, envName = l.EnvName, value = l.Value }),
            missing,
        }, ct);
    }

    /// <summary>
    /// Which running processes on this daemon started with which secrets (SPEC §5.5): names, process
    /// ids and start times. Settings compares a start time with a secret's <c>rotatedAt</c> to say
    /// what still runs with the previous value, and lists a deleted secret's holders.
    /// </summary>
    private async Task HandleUsage(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        await client.ReplyAsync(request, new
        {
            usage = _usage.BySecret().OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new
            {
                name = kv.Key,
                processes = kv.Value.OrderBy(u => u.StartedAt).Select(u => new { processId = u.ProcessId, startedAt = u.StartedAt }),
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

    private static object WireGrant(SecretLease l) => new
    {
        name = l.Name,
        envName = l.EnvName,
        value = l.Value,
        delivery = l.Delivery,
        expiresAt = l.ExpiresAt,
        byWildcard = true,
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
