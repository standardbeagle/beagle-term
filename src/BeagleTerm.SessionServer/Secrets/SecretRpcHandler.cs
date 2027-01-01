using BeagleTerm.Secrets;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// <c>secret.*</c> (docs/design/secrets/SPEC.md). Two halves, one per role a daemon can play:
/// <list type="bullet">
/// <item><b>The vault</b> — only the local daemon has one: <c>secret.list</c>, <c>secret.put</c>,
/// <c>secret.update</c>, <c>secret.delete</c>, and the two a value leaves the vault by, both to the GUI
/// backend: <c>secret.leasesFor</c>, which it lends on to a remote host's daemon, and <c>secret.credential</c>,
/// for a login it makes itself. A daemon without a vault answers these with <c>reason: "no-vault"</c>.</item>
/// <item><b>The lease cache</b> — every daemon: <c>secret.lease</c> takes values in memory,
/// <c>secret.revoke</c> gives them to nothing any more, <c>secret.status</c> says what is held (names, never values),
/// and <c>secret.resolve</c> hands held values to a program on this host that asks by name
/// (<c>bctl secret run</c> — SPEC §5.3 on-request delivery).</item>
/// </list>
/// No log line ever carries a value. Errors name the field, never echo the input.
/// </summary>
/// <remarks>
/// A terminal and the vault's changes:
/// <list type="bullet">
/// <item><c>secret.put</c>, <c>secret.update</c>, <c>secret.delete</c>: refused (<see cref="RefusedTerminalAsync"/>); they are
/// the window's.</item>
/// <item><c>secret.store</c>, <c>secret.setDelivery</c>, <c>secret.backup.hook.set</c>: the user is asked in a local window
/// (<see cref="AsksUser"/>).</item>
/// </list>
/// Who is answered, for each method that replies with a value:
/// <list type="bullet">
/// <item><c>secret.leasesFor</c>, <c>secret.credential</c> and <c>secret.recovery.create</c> (the recovery key): anyone but a
/// terminal (<see cref="RefusedTerminalAsync"/>).</item>
/// <item><c>secret.takeStore</c>: the user's local window, and no terminal.</item>
/// <item><c>secret.resolve</c>: any caller, terminals included. It is what <c>bctl secret run</c> asks, and gives what this
/// host holds.</item>
/// </list>
/// The rule knows a terminal by its token. A program of this user that shows none is answered: the boundary is the
/// owner-only socket (SPEC §4.1).
/// </remarks>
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
        SecretUsage? usage = null, System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>? clients = null,
        SecretBackupService? backup = null)
    {
        _clients = clients;
        _backup = backup;
        _vault = vault;
        _usage = usage ?? SecretUsage.Process;
        _cache = cache;
        _time = time ?? TimeProvider.System;
        _vaultProblem = vaultProblem;

        Register("secret.list", RpcWork.Plumbing, HandleList);
        Register("secret.put", RpcWork.Plumbing, HandlePut);
        Register("secret.update", RpcWork.Plumbing, HandleUpdate);
        Register("secret.delete", RpcWork.Plumbing, HandleDelete);
        Register("secret.leasesFor", RpcWork.Plumbing, HandleLeasesFor);
        Register("secret.credential", RpcWork.Plumbing, HandleCredential);
        Register("secret.lease", RpcWork.Plumbing, HandleLease);
        Register("secret.revoke", RpcWork.Plumbing, HandleRevoke);
        Register("secret.status", RpcWork.Plumbing, HandleStatus);
        Register("secret.resolve", RpcWork.Plumbing, HandleResolve);
        Register("secret.usage", RpcWork.Plumbing, HandleUsage);
        RegisterStore();
        RegisterBackup();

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
        // A name or an alias; an alias two held secrets share is an error naming both, never a pick.
        BeagleTerm.PowerShell.Secrets.SecretService.Resolver = name =>
        {
            var (lease, conflict) = SecretVariables.Find(cache.Snapshot(), name);
            if (conflict is not null) throw new InvalidOperationException(conflict.Message);
            return lease is null ? null : (lease.Name, lease.Aliases, lease.Value);
        };
        BeagleTerm.PowerShell.Secrets.SecretService.Lister = () =>
            [.. cache.Snapshot().OrderBy(l => l.Name, StringComparer.Ordinal).Select(l => (l.Name, l.Aliases, l.Delivery))];
        // The session runspaces' own view (SPEC §5.4): $KEY / $env:KEY / the secret: drive. Each secret
        // carries the variables it is set as HERE — a contested one is left out (SecretVariables).
        BeagleTerm.PowerShell.SessionSecretSource.Current = () =>
        {
            var (version, held) = cache.VersionedSnapshot();
            return (version, [.. held.Select(l => new BeagleTerm.PowerShell.HeldSessionSecret(
                l.Name, cache.DeliveredVariables(l), l.Value, SecretDelivery.InTerminal(l.Delivery, agent: false)))]);
        };
    }

    /// <summary>One lending at a time, from the vault's read to the cache's write: a slower one would put back a secret deleted meanwhile.</summary>
    private readonly object _lending = new();

    private void LendToSelf()
    {
        if (_vault is null) return;
        try
        {
            lock (_lending)
            {
                var leases = _vault.LeasesFor(SecretPolicy.LocalConnectionKey, DateTimeOffset.MaxValue);
#if STATEWALK_SEAMS
                StatewalkSeams.At("secret.lending");
#endif
                _cache.Lease(leases, replace: true);
            }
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
        // `forHost`: only what that host may be given. Said back, so a caller asking for a host's part never takes the whole for it.
        var forHost = request.GetStringParam("forHost");
        await client.ReplyAsync(request, new
        {
            protection = vault.Protector.Kind,
            osProtected = vault.Protector.IsOsProtected,
            secrets = vault.List().Where(m => forHost is null || SecretPolicy.Allows(m.Scopes, forHost)).Select(Describe),
            conflicts = forHost is null ? vault.Conflicts().Select(WireConflict) : [],
            forHost,
        }, ct);
    }

    private async Task HandlePut(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefusedTerminalAsync(client, request, ct)) return;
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
            var meta = vault.Put(name, value, StringList(request, "aliases"), request.GetStringParam("description"),
                request.GetStringParam("delivery"), StringList(request, "scopes"), legacyEnvName: request.GetStringParam("envName"));
            VaultChanged();
            await client.ReplyAsync(request, new { secret = Describe(meta) }, ct);
        }
        catch (ArgumentException ex)
        {
            await BadAsync(client, request, ex.Message, ct);
        }
    }

    private async Task HandleUpdate(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefusedTerminalAsync(client, request, ct)) return;
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        if (request.GetStringParam("name") is not { } name)
        {
            await BadAsync(client, request, "name is required", ct);
            return;
        }
        try
        {
            var meta = vault.Update(name, StringList(request, "aliases"), request.GetStringParam("description"),
                request.GetStringParam("delivery"), StringList(request, "scopes"), legacyEnvName: request.GetStringParam("envName"));
            if (meta is null)
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "No such secret", new { reason = "not-found" }, ct);
            else
            {
                VaultChanged();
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
        if (await RefusedTerminalAsync(client, request, ct)) return;
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        if (request.GetStringParam("name") is not { } name)
        {
            await BadAsync(client, request, "name is required", ct);
            return;
        }
        var deleted = vault.Delete(name);
        if (deleted) VaultChanged();
        await client.ReplyAsync(request, new { deleted }, ct);
    }

    /// <summary>
    /// The secrets a host may have, with their values, as leases. Asked by the GUI backend for a
    /// remote host it is connected to; the answer goes down that host's bridge as <c>secret.lease</c>.
    /// The same caller rule as <c>secret.credential</c>, and only for a key a host connects under
    /// (<see cref="SecretPolicy.IsHostKey"/>).
    /// </summary>
    private async Task HandleLeasesFor(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefusedTerminalAsync(client, request, ct)) return;
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        if (request.GetStringParam("connectionKey") is not { Length: > 0 and <= 512 } key)
        {
            await BadAsync(client, request, "connectionKey is required", ct);
            return;
        }
        if (!SecretPolicy.IsHostKey(key))
        {
            await BadAsync(client, request, "connectionKey is not a host's", ct);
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

    /// <summary>
    /// A secret's value for a login the GUI backend makes itself — a remembered SSH password
    /// (<c>SshLoginPasswords</c>) — under the rule <see cref="CredentialValue"/> already applies to a
    /// <c>psremote://</c> credential: only an EXPLICIT <c>host:</c> scope naming one of <c>keys</c>
    /// counts, never <c>hosts:*</c>. The keys a caller names are login identities
    /// (<c>ssh-login:user@host:22</c>), which are never a session server's connection key:
    /// <c>secret.leasesFor</c> refuses them, so such a secret is never lent to a host.
    /// A terminal is refused (<see cref="RefusedTerminalAsync"/>).
    /// </summary>
    private async Task HandleCredential(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await RefusedTerminalAsync(client, request, ct)) return;
        if (await NoVaultAsync(client, request, ct) is not { } vault) return;
        var name = request.GetStringParam("name");
        var keys = StringList(request, "keys");
        if (!SecretRules.IsValidName(name) || keys is not { Count: > 0 and <= 8 } || keys.Any(k => k.Length is 0 or > 512))
        {
            await BadAsync(client, request, "name and keys are required", ct);
            return;
        }
        var value = vault.CredentialValue(name!, keys);
        ServerLog.Log($"[secrets] login credential {name}: {(value is null ? "none" : "given")}");
        // A dictionary, so "none" is an explicit null rather than an omitted field.
        await client.ReplyAsync(request, new Dictionary<string, string?> { ["value"] = value }, ct);
    }

    // --- The lease cache ------------------------------------------------------------------------

    /// <summary>
    /// Another host lent this one secrets: done after a pass over the crash notes, which name them, so the next session server
    /// waits for them before it reads what a chat printed. A chat whose output does not pause for its note gets it with a later pass. This host's own (<see cref="LendToSelf"/>) the next one has from the vault.
    /// </summary>
    internal Func<Task>? Lent { get; set; }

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
        // Before the answer: what runs with the secret from then on may print it at once.
        if (Lent?.Invoke() is { } written) await Task.WhenAny(written, Task.Delay(ProcessRpcHandler.WriteDownWait, ct));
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
            // Whether this caller's store, delivery change or backup hook waits for the user.
            asksUser = AsksUser(client, request),
            held = _cache.Snapshot().Select(l => new
            {
                name = l.Name,
                aliases = l.Aliases,
                envName = l.LegacyEnvName,
                delivery = l.Delivery,
                expiresAt = l.ExpiresAt == DateTimeOffset.MaxValue ? (DateTimeOffset?)null : l.ExpiresAt,
            }),
            conflicts = _cache.Conflicts.Select(WireConflict),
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
        IReadOnlyList<SecretLease> chosen;
        IReadOnlyList<string> missing = [];
        IReadOnlyList<SecretVariableConflict> conflicts;
        if (names is null || names.Count == 0) (chosen, conflicts) = _cache.ResolveAll();
        else (chosen, missing, conflicts) = _cache.Resolve(names);
        if (conflicts.Count > 0)
        {
            // Two secrets would set one variable: refuse rather than hand the caller either value.
            ServerLog.Log($"[secrets] refused to resolve: {conflicts.Count} variable conflict(s)");
            await ConflictAsync(client, request, conflicts, ct);
            return;
        }
        ServerLog.Log($"[secrets] resolved {chosen.Count} secret(s) for a local caller ({missing.Count} not held)");
        await client.ReplyAsync(request, new
        {
            // `variables`: exactly what to set (name, then aliases). `envName` is for a bctl from
            // before aliases, which sets that one variable.
            values = chosen.Select(l => new { name = l.Name, aliases = l.Aliases, variables = l.Variables, envName = l.LegacyEnvName, value = l.Value }),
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

    /// <summary>
    /// A conflict refused at the point of use: every pair named in the message and in
    /// <c>data.conflicts</c>, names and variables only.
    /// </summary>
    internal static Task ConflictAsync(ServerClient client, JsonRpcRequest request, IReadOnlyList<SecretVariableConflict> conflicts,
        CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, string.Join("; ", conflicts.Select(c => c.Message)),
            new { reason = "secret-conflict", conflicts = conflicts.Select(WireConflict) }, ct);

    internal static object WireConflict(SecretVariableConflict c) => new { variable = c.Variable, secrets = new[] { c.Secret, c.Other } };

    private static object Describe(SecretMetadata m) => new
    {
        name = m.Name,
        aliases = m.Aliases,
        // For a GUI from before aliases (one release): the secret is always set as its name now.
        envName = m.Name,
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

    // A lease carries `envName` for a host daemon from before aliases: it sets that one variable.
    private static object WireGrant(SecretLease l) => new
    {
        name = l.Name,
        aliases = l.Aliases,
        envName = l.LegacyEnvName,
        value = l.Value,
        delivery = SecretDelivery.ToWire(l.Delivery).Delivery,
        agents = SecretDelivery.ToWire(l.Delivery).Agents,
        expiresAt = l.ExpiresAt,
        byWildcard = true,
    };

    private static object WireLease(SecretLease l) => new
    {
        name = l.Name,
        aliases = l.Aliases,
        envName = l.LegacyEnvName,
        value = l.Value,
        delivery = SecretDelivery.ToWire(l.Delivery).Delivery,
        agents = SecretDelivery.ToWire(l.Delivery).Agents,
        expiresAt = l.ExpiresAt,
    };

    private static SecretLease? ParseLease(JsonElement el, DateTimeOffset now)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        string? Str(string n) => el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var name = Str("name");
        var envName = Str("envName");
        var value = Str("value");
        var delivery = Str("delivery") ?? SecretDelivery.Auto;
        if (!SecretRules.IsValidName(name) || (envName is not null && !SecretRules.IsValidName(envName))
            || SecretRules.ValueProblem(value) is not null || !SecretDelivery.IsValid(delivery))
            return null;
        // `aliases` from a current vault; a vault from before aliases sends only `envName`.
        IReadOnlyList<string> aliases;
        try
        {
            aliases = el.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array
                ? SecretVariables.Normalize(name!, al.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() : null))
                : SecretVariables.FromLegacyEnvName(name!, envName);
        }
        catch (ArgumentException)
        {
            return null;
        }
        var expiresAt = now + DefaultLeaseLifetime;
        if (el.TryGetProperty("expiresAt", out var exp) && exp.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(exp.GetString(), out var parsed))
            expiresAt = parsed;
        delivery = SecretDelivery.FromWire(delivery, el.TryGetProperty("agents", out var ag) && ag.ValueKind == JsonValueKind.True);
        // A lease never outlives the cap, whatever the sender asked for: an unrenewed host forgets.
        if (expiresAt > now + MaxLeaseLifetime) expiresAt = now + MaxLeaseLifetime;
        if (expiresAt <= now) return null;
        return new SecretLease(name!, aliases, value!, delivery, expiresAt);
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

    /// <summary>
    /// The caller rule of the methods that are the window's alone: true, and refused with <c>not-you</c>,
    /// when a terminal asks (<see cref="CallerIdentity.IsTerminal"/>).
    /// </summary>
    private static async Task<bool> RefusedTerminalAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!CallerIdentity.IsTerminal(client, request)) return false;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "This is not open to a terminal; use Settings > Secrets", new { reason = "not-you" }, ct);
        return true;
    }

    /// <summary>
    /// Whether a change this caller wants is a question to the user: always on a host without a vault, and for a terminal
    /// (<see cref="CallerIdentity.IsTerminal"/>) on the vault's own computer too.
    /// </summary>
    private bool AsksUser(ServerClient client, JsonRpcRequest request) => _vault is null || CallerIdentity.IsTerminal(client, request);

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
