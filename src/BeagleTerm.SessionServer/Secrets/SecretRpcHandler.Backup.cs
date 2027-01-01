using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// The recovery key, backups, the after-backup hook and restore (SPEC §4.4, §4.5):
/// <list type="bullet">
/// <item><c>secret.recovery.create</c> / <c>confirm</c> / <c>cancel</c> — a key shown once, committed when its last group is retyped.</item>
/// <item><c>secret.backup.status</c> / <c>configure</c> / <c>now</c> — the folder and how the last backup went.</item>
/// <item><c>secret.backup.hook.set</c> / <c>clear</c> / <c>test</c> / <c>log</c> — the command run after each backup.</item>
/// <item><c>secret.restore.inspect</c> / <c>secret.restore</c> — open a backup with its recovery key and merge it.</item>
/// </list>
/// A terminal's <c>configure</c>, <c>hook.set</c> and <c>restore</c> are requests to the user, over the question <c>secret.store</c>
/// asks (<c>secret.folderRequested</c>, <c>secret.hookRequested</c>, <c>secret.restoreRequested</c>).
/// Only the local daemon (the vault's) does any of it, except a restore on a host without a vault, which
/// is relayed to the window exactly as <c>secret.store</c> is. The recovery key goes out once, in the
/// reply to <c>create</c>, never to a terminal; nothing logs it, and no error carries it or a value.
/// </summary>
internal sealed partial class SecretRpcHandler
{
    private readonly SecretBackupService? _backup;

    /// <summary>The backup service, when this daemon keeps the vault (the daemon wires its alerts).</summary>
    internal SecretBackupService? Backup => _backup;

    private void RegisterBackup()
    {
        Register("secret.recovery.create", HandleRecoveryCreate);
        Register("secret.recovery.confirm", HandleRecoveryConfirm);
        Register("secret.recovery.cancel", HandleRecoveryCancel);
        Register("secret.backup.status", HandleBackupStatus);
        Register("secret.backup.configure", HandleBackupConfigure);
        Register("secret.backup.now", HandleBackupNow);
        Register("secret.backup.hook.set", HandleHookSet);
        Register("secret.backup.hook.clear", HandleHookClear);
        Register("secret.backup.hook.test", HandleHookTest);
        Register("secret.backup.hook.log", HandleHookLog);
        Register("secret.restore.inspect", HandleRestoreInspect);
        Register("secret.restore", HandleRestore);
    }

    /// <summary>
    /// A vault change: the local host's leases follow it, a backup is scheduled, and the windows on this computer are
    /// told (<c>secret.vaultChanged</c>, without a name), which lend the new answer to the hosts they are connected to.
    /// </summary>
    private void VaultChanged()
    {
        LendToSelf();
        _backup?.NotifyChanged();
        var windows = _clients?.Values.Where(c => c.IsLocalWindow).ToArray() ?? [];
        // A window that went away lends afresh on its next connect.
        _ = TellAsync(windows, JsonRpcProtocol.SerializeNotification("secret.vaultChanged", new { }), CancellationToken.None);
    }

    // --- The recovery key ---------------------------------------------------------------------

    private async Task HandleRecoveryCreate(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, _) = (here.Vault, here.Service);
        var replaces = vault.Recovery is not null;
        var (id, formatted, expiresAt) = vault.BeginRecovery();
        ServerLog.Log("[secrets] a recovery key was generated and is waiting to be confirmed");
        await client.ReplyAsync(request, new
        {
            pendingId = id,
            recoveryKey = formatted,
            expiresAt,
            replaces,
            groupLength = RecoveryKey.GroupLength,
        }, ct);
    }

    private async Task HandleRecoveryConfirm(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, _) = (here.Vault, here.Service);
        try
        {
            var wrap = vault.ConfirmRecovery(request.GetStringParam("pendingId"), request.GetStringParam("lastGroup"));
            VaultChanged();
            await client.ReplyAsync(request, new { keyId = wrap.KeyId, shortId = RecoveryKey.ShortId(wrap.KeyId), createdAt = wrap.CreatedAt }, ct);
        }
        catch (SecretBackupException ex)
        {
            await BackupErrorAsync(client, request, ex, ct);
        }
    }

    private async Task HandleRecoveryCancel(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, _) = (here.Vault, here.Service);
        vault.CancelRecovery(request.GetStringParam("pendingId"));
        await client.ReplyAsync(request, new { ok = true }, ct);
    }

    // --- Backups ------------------------------------------------------------------------------

    private async Task HandleBackupStatus(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, backup) = (here.Vault, here.Service);
        await client.ReplyAsync(request, Status(vault, backup), ct);
    }

    private async Task HandleBackupConfigure(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, backup) = (here.Vault, here.Service);
        string? folder;
        try
        {
            folder = SecretBackupService.FolderOf(request.GetStringParam("folder"));
        }
        catch (ArgumentException ex)
        {
            await BadAsync(client, request, ex.Message, ct);
            return;
        }
        if (AsksUser(client, request))
        {
            // Without a folder: no more backups.
            await AskWindowsAsync(client, request, new PendingStore(new { folder }, "changed", client.Id, oneVault: true), "secret.folderRequested",
                id => new { storeId = id, processId = CallerIdentity.Of(client, request).ProcessId, folder, currentFolder = backup.Snapshot().Folder },
                new AskWords("approve the backup folder", "set the backup folder", "nothing was changed"),
                (_, answer) => new { result = answer.TryGetProperty("result", out var r) ? r : default(JsonElement?), status = Status(vault, backup) }, ct);
            return;
        }
        backup.Configure(folder);
        // A folder that is set gets its first backup now, so Settings shows at once whether it works.
        SecretBackupResult? result = folder is null ? null : await backup.RunAsync("manual");
        await client.ReplyAsync(request, new { result = Wire(result), status = Status(vault, backup) }, ct);
    }

    private async Task HandleBackupNow(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, backup) = (here.Vault, here.Service);
        var result = await backup.RunAsync("manual");
        await client.ReplyAsync(request, new { result = Wire(result), status = Status(vault, backup) }, ct);
    }

    private async Task HandleHookSet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, backup) = (here.Vault, here.Service);
        var seconds = GetIntParam(request, "timeoutSeconds");
        SecretBackupHookSettings hook;
        try
        {
            hook = SecretBackupService.HookOf(request.GetStringParam("command") ?? "", StringList(request, "secrets") ?? [],
                seconds is > 0 ? TimeSpan.FromSeconds(seconds.Value) : null);
        }
        catch (ArgumentException ex)
        {
            await BadAsync(client, request, ex.Message, ct);
            return;
        }
        if (!AsksUser(client, request))
        {
            backup.SetHook(hook);
            await client.ReplyAsync(request, Status(vault, backup), ct);
            return;
        }
        var asked = new { command = hook.Command, secrets = hook.Secrets, timeoutSeconds = hook.TimeoutSeconds };
        await AskWindowsAsync(client, request, new PendingStore(asked, "changed", client.Id, oneVault: true), "secret.hookRequested",
            id => new { storeId = id, processId = CallerIdentity.Of(client, request).ProcessId, asked.command, asked.secrets, asked.timeoutSeconds },
            new AskWords("approve the backup command", "set the backup command", "nothing was changed"),
            (_, _) => Status(vault, backup), ct);
    }

    private async Task HandleHookClear(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, backup) = (here.Vault, here.Service);
        backup.ClearHook();
        await client.ReplyAsync(request, Status(vault, backup), ct);
    }

    private async Task HandleHookTest(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (vault, backup) = (here.Vault, here.Service);
        SecretBackupHookResult result;
        try
        {
            result = await backup.TestHookAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or SecretBackupException or IOException or UnauthorizedAccessException)
        {
            await BadAsync(client, request, ex is ArgumentException or SecretBackupException ? ex.Message : "The newest backup could not be read", ct);
            return;
        }
        // The run's outcome is nested: a top-level `ok: false` is read by the frontend's request layer as
        // the request having failed (rpc.ts), which hid a hook that ran and failed behind an error.
        await client.ReplyAsync(request, new
        {
            run = new { ok = result.Ok, outcome = result.Outcome, exitCode = result.ExitCode, message = result.Message },
            status = Status(vault, backup),
        }, ct);
    }

    private async Task HandleHookLog(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await BackupHereAsync(client, request, ct) is not { } here) return;
        var (_, backup) = (here.Vault, here.Service);
        await client.ReplyAsync(request, new { log = backup.Hook.Tail(), path = backup.Hook.LogPath }, ct);
    }

    private static object? Wire(SecretBackupResult? r) =>
        r is null ? null : new { ok = r.Ok, file = r.File, failure = r.Failure, message = r.Message };

    /// <summary>Everything Settings and <c>bctl secret backup-status</c> show. Never a value, never a key.</summary>
    private object Status(SecretVault vault, SecretBackupService backup)
    {
        var s = backup.Snapshot();
        var recovery = vault.Recovery;
        var state = recovery is null ? SecretBackupException.NoRecoveryKey
            : s.Folder is null ? "no-folder"
            : s.LastFailure is not null ? "failing"
            : s.LastSuccessAt is { } ok && _time.GetUtcNow() - ok > SecretBackupService.Daily * 2 ? "stale"
            : s.LastSuccessAt is null ? "pending"
            : "ok";
        return new
        {
            state,
            instance = backup.Instance,
            machine = backup.Machine,
            recovery = recovery is null ? null : new { keyId = recovery.KeyId, shortId = RecoveryKey.ShortId(recovery.KeyId), createdAt = recovery.CreatedAt },
            folder = s.Folder,
            lastSuccessAt = s.LastSuccessAt,
            lastFile = s.LastFile,
            lastAttemptAt = s.LastAttemptAt,
            lastFailure = s.LastFailure,
            lastFailureAt = s.LastFailureAt,
            lastFailureMessage = s.LastFailure is { } f && SecretBackupService.Reasons.TryGetValue(f, out var m) ? m : null,
            hook = s.Hook is null ? null : new { command = s.Hook.Command, secrets = s.Hook.Secrets, timeoutSeconds = s.Hook.TimeoutSeconds },
            hookState = s.Hook is null ? null : new
            {
                lastRunAt = s.HookState.LastRunAt,
                lastSuccessAt = s.HookState.LastSuccessAt,
                lastFailureAt = s.HookState.LastFailureAt,
                lastExitCode = s.HookState.LastExitCode,
                lastOutcome = s.HookState.LastOutcome,
                lastMessage = s.HookState.LastMessage,
                lastReason = s.HookState.LastReason,
            },
            keep = new { newest = SecretBackupService.KeepNewest, weeks = SecretBackupService.KeepWeeks },
        };
    }

    // --- Restore ------------------------------------------------------------------------------

    private async Task HandleRestoreInspect(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ReadBackupAsync(client, request, ct) is not (_, { } opened)) return;
        try
        {
            var plan = _vault?.PlanRestore(opened);
            var h = opened.Header;
            await client.ReplyAsync(request, new
            {
                from = new
                {
                    instance = h.Instance,
                    machine = h.Machine,
                    createdAt = h.CreatedAt,
                    keyId = h.Recovery?.KeyId,
                    shortId = RecoveryKey.ShortId(h.Recovery?.KeyId),
                },
                hasVault = _vault is not null,
                secrets = plan is not null
                    ? plan.Select(p => (object)new { name = p.Name, status = p.Status, backupUpdatedAt = p.BackupUpdatedAt,
                        localUpdatedAt = p.LocalUpdatedAt, newer = p.Newer })
                    : opened.Secrets.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => (object)new { name = s.Name, status = "unknown",
                        backupUpdatedAt = s.UpdatedAt }),
            }, ct);
        }
        finally
        {
            SecretVault.Forget(opened);
        }
    }

    private async Task HandleRestore(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await ReadBackupAsync(client, request, ct) is not ({ } bytes, { } opened)) return;
        try
        {
            if (_vault is not { } vault)
            {
                // No vault here (a WSL/SSH host): the window approves, exactly as for `secret set`, and the
                // store relay narrows scopes to this computer and that host. `choices` and `names` are for a vault.
                var items = opened.Secrets.Select(s => new StoreItem(s.Name, s.Value, s.Aliases, s.Description, s.Delivery, s.Scopes)).ToList();
                if (items.Count == 0)
                {
                    await client.ReplyAsync(request, new { stored = Array.Empty<string>(), via = "window" }, ct);
                    return;
                }
                if (items.Count > MaxStoreItems)
                {
                    await BadAsync(client, request, $"A backup of more than {MaxStoreItems} secrets is restored on the computer that runs BeagleTerm", ct);
                    return;
                }
                await AskWindowToStoreAsync(client, request, items, request.GetParam("replace") is { ValueKind: JsonValueKind.True }, ct);
                return;
            }

            Dictionary<string, string>? choices = null;
            if (request.GetParam("choices") is { ValueKind: JsonValueKind.Object } c)
            {
                choices = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var p in c.EnumerateObject().Take(SecretBackupFile.MaxSecrets))
                    if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is "backup" or "local")
                        choices[p.Name] = p.Value.GetString()!;
            }
            var asks = AsksUser(client, request);
            var outcome = vault.Restore(opened, request.GetStringParam("onConflict"), choices,
                request.GetParam("names") is null ? null : StringList(request, "names") ?? [], checkOnly: asks);
            var changes = outcome.Added.Count + outcome.Replaced.Count > 0 || outcome.Recovery == "adopted";
            if (asks && changes)
            {
                await AskWindowToRestoreAsync(client, request, bytes, opened, outcome, ct);
                return;
            }
            if (changes) VaultChanged();
            await client.ReplyAsync(request, new
            {
                added = outcome.Added,
                replaced = outcome.Replaced,
                keptLocal = outcome.KeptLocal,
                same = outcome.Same,
                recovery = outcome.Recovery,
                via = "vault",
            }, ct);
        }
        catch (SecretBackupException ex)
        {
            await BackupErrorAsync(client, request, ex, ct);
        }
        catch (ArgumentException ex)
        {
            // A rule the merged vault would break (two secrets setting one variable): names only.
            await BadAsync(client, request, ex.Message, ct);
        }
        finally
        {
            SecretVault.Forget(opened);
        }
    }

    /// <summary>
    /// The windows are told what the restore would do (<paramref name="would"/>), each secret as it would be stored, and never a
    /// value or the recovery key. The one the user approves in takes the backup with its key, and restores what it showed.
    /// </summary>
    private Task AskWindowToRestoreAsync(ServerClient client, JsonRpcRequest request, byte[] bytes, SecretVault.OpenedBackup opened,
        SecretVault.RestoreOutcome would, CancellationToken ct)
    {
        var taking = would.Added.Concat(would.Replaced).ToHashSet(StringComparer.Ordinal);
        return AskWindowsAsync(client, request,
            new PendingStore(new { content = Convert.ToBase64String(bytes), recoveryKey = request.GetStringParam("recoveryKey") },
                "restored", client.Id, oneVault: true),
            "secret.restoreRequested", id => new
            {
                storeId = id,
                processId = CallerIdentity.Of(client, request).ProcessId,
                secrets = opened.Secrets.Where(s => taking.Contains(s.Name)).OrderBy(s => s.Name, StringComparer.Ordinal)
                    .Select(s => new { name = s.Name, aliases = s.Aliases, description = s.Description, delivery = s.Delivery, scopes = s.Scopes }),
                replaced = would.Replaced,
                keptLocal = would.KeptLocal,
                same = would.Same,
                adoptsRecoveryKey = would.Recovery == "adopted",
            },
            new AskWords("approve the restore", "restore the backup", "nothing was restored"),
            (_, answer) =>
            {
                JsonElement? Said(string name) => answer.TryGetProperty(name, out var v) ? v : null;
                return new { added = Said("added"), replaced = Said("replaced"), keptLocal = Said("keptLocal"), same = Said("same"),
                    recovery = Said("recovery"), via = "window" };
            }, ct);
    }

    /// <summary>
    /// The file (by <c>path</c> on this host, or its bytes as base64 <c>content</c>), bounded before it is
    /// read, and what it opens to with <c>recoveryKey</c>. Replies the refusal itself and returns null.
    /// </summary>
    private async Task<(byte[] Bytes, SecretVault.OpenedBackup Opened)?> ReadBackupAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            if (request.GetStringParam("content") is { } content)
            {
                if (content.Length > (SecretBackupFile.MaxBytes + 2) / 3 * 4)
                    throw new SecretBackupException(SecretBackupException.BadBackup, "That file is too large to be a BeagleTerm backup");
                try { bytes = Convert.FromBase64String(content); }
                catch (FormatException) { throw new SecretBackupException(SecretBackupException.BadBackup, "The backup's content did not arrive intact"); }
            }
            else if (request.GetStringParam("path") is { Length: > 0 and <= 4096 } path && Path.IsPathFullyQualified(path))
            {
                var info = new FileInfo(path);
                if (!info.Exists) throw new SecretBackupException(SecretBackupException.BadBackup, "There is no file at that path");
                if (info.Length > SecretBackupFile.MaxBytes)
                    throw new SecretBackupException(SecretBackupException.BadBackup, "That file is too large to be a BeagleTerm backup");
                try { bytes = File.ReadAllBytes(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ServerLog.Log($"[secrets] could not read a backup to restore: {ex.GetType().Name}");
                    throw new SecretBackupException(SecretBackupException.BadBackup, "The backup file could not be read");
                }
            }
            else
            {
                await BadAsync(client, request, "Give the backup file's full path", ct);
                return null;
            }
            var opened = SecretVault.OpenBackup(bytes, request.GetStringParam("recoveryKey"));
            ServerLog.Log($"[secrets] opened a backup of {opened.Secrets.Count} secret(s) to restore");
            return (bytes, opened);
        }
        catch (SecretBackupException ex)
        {
            ServerLog.Log($"[secrets] a backup was refused: {ex.Reason}");
            await BackupErrorAsync(client, request, ex, ct);
            return null;
        }
    }

    private static Task BackupErrorAsync(ServerClient client, JsonRpcRequest request, SecretBackupException ex, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, ex.Message, new { reason = ex.Reason, names = ex.Names }, ct);

    /// <summary>
    /// The vault and its backup service, or the refusal: a host without the vault does not keep backups
    /// and never takes a hook (it would run commands on this computer as the user).
    /// </summary>
    private sealed record BackupHere(SecretVault Vault, SecretBackupService Service);

    private async Task<BackupHere?> BackupHereAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_vault is { } vault && _backup is { } backup) return new BackupHere(vault, backup);
        if (_vault is null && _vaultProblem is not null)
        {
            await NoVaultAsync(client, request, ct);
            return null;
        }
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
            "Recovery keys, backups and the backup hook are set on the computer that runs BeagleTerm " +
            "(Settings › Secrets, or bctl there)", new { reason = "not-here" }, ct);
        return null;
    }
}
