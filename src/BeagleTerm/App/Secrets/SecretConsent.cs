using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Handlers;

namespace BeagleTerm.App.Secrets;

/// <summary>What the user said to "Use these secrets on this host?" (SPEC §6.2).</summary>
internal enum SecretConsentAnswer
{
    /// <summary>Add a <c>host:</c> scope for each, so it is never asked again for this host.</summary>
    AllowHost,
    /// <summary>Lend them over this connection only; a reconnect asks again. Policy is unchanged.</summary>
    AllowOnce,
    /// <summary>Do not lend them to this host, and do not ask again while this app runs.</summary>
    Deny,
    /// <summary>No answer (dismissed, timed out, nobody to ask): lend nothing now, ask on the next connect.</summary>
    NotNow,
    /// <summary>"Store in BeagleTerm" — the answer to a host's request to add secrets to the vault.</summary>
    Store,
    /// <summary>"Change" — the answer to a request to change how secrets are handed to new terminals, or the backup folder or command, or to restore a backup.</summary>
    Change,
}

/// <summary>A secret a terminal wants stored, as it would be in the vault. Never its value.</summary>
internal sealed record SecretToStore(string Name, IReadOnlyList<string> Aliases, IReadOnlyList<string> Scopes, string Delivery, string? Description);

/// <summary>
/// What a terminal on this computer wants to change in the vault. <paramref name="Kind"/> is "store" (with
/// <paramref name="Stores"/>), "delivery" (with <paramref name="Delivery"/>), "hook" (with <paramref name="Command"/>, run
/// after each backup with the secrets <paramref name="Names"/>), "folder" (with <paramref name="Folder"/>, where backups go) or
/// "restore" (with <paramref name="Stores"/>, what it would add or replace).
/// </summary>
/// <param name="ProcessId">The terminal, when it is still there.</param>
/// <param name="Folder">Null: no more backups.</param>
/// <param name="AdoptsRecoveryKey">The restore would make the backup's recovery key this computer's.</param>
internal sealed record SecretTerminalQuestion(string Kind, string? ProcessId, IReadOnlyList<string> Names,
    IReadOnlyList<string>? Replacing = null, IReadOnlyList<SecretToStore>? Stores = null, string? Delivery = null,
    string? Command = null, int? TimeoutSeconds = null, string? Folder = null, string? CurrentFolder = null, bool AdoptsRecoveryKey = false);

/// <summary>Asks the user whether secrets that reach a host only through <c>hosts:*</c> may go there.</summary>
internal interface ISecretConsentAsker
{
    Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct);

    /// <summary>
    /// "Store these secrets from this host?" — a program there asked (<c>bctl secret set</c>).
    /// Store, Deny or NotNow; <paramref name="replacing"/> names the ones already in the vault.
    /// </summary>
    Task<SecretConsentAnswer> AskStoreAsync(string connectionKey, IReadOnlyList<string> names, IReadOnlyList<string> replacing,
        CancellationToken ct) => Task.FromResult(SecretConsentAnswer.NotNow);

    /// <summary>
    /// "Hand these secrets out only when asked for?" — a program on that host asked (<c>bctl secret delivery</c>).
    /// Change, Deny or NotNow; <paramref name="names"/> are the ones that would change.
    /// </summary>
    Task<SecretConsentAnswer> AskDeliveryAsync(string connectionKey, IReadOnlyList<string> names, string delivery,
        CancellationToken ct) => Task.FromResult(SecretConsentAnswer.NotNow);

    /// <summary>
    /// A terminal on this computer asked for a change to the vault. Store (a store), Change (the others), Deny or NotNow.
    /// </summary>
    Task<SecretConsentAnswer> AskTerminalAsync(SecretTerminalQuestion question, CancellationToken ct) =>
        Task.FromResult(SecretConsentAnswer.NotNow);
}

/// <summary>
/// The question as a frontend dialog: <c>secret:consentRequested</c> out, <c>secret:consent</c> back,
/// matched on the question's <c>correlationId</c>; <c>secret:consentClosed</c> takes it off screen
/// when it is answered elsewhere or times out. A page that mounts while a question is open asks for
/// it again with <c>secret:consentPending</c>.
/// </summary>
/// <remarks>
/// An unanswered question is <see cref="SecretConsentAnswer.NotNow"/>, never Deny: silence must not
/// be remembered as the user's decision (the same rule the replace-server question keeps).
/// </remarks>
internal sealed class SecretConsentService : ISecretConsentAsker
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    /// <summary><c>Kind</c> is "lend" (may this host have them?), "store" (may this host add them?) or "delivery" (may it change how they are handed out?).
    /// <c>Terminal</c>: a terminal on this computer asks, and not a host.</summary>
    private sealed record Pending(TaskCompletionSource<SecretConsentAnswer> Answer, string ConnectionKey,
        IReadOnlyList<string> Names, DateTimeOffset Deadline, string Kind = "lend", IReadOnlyList<string>? Replacing = null,
        string? Delivery = null, SecretTerminalQuestion? Terminal = null);

    private readonly Action<string, object> _send;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    public SecretConsentService(MessageSender sender, TimeSpan? timeout = null, TimeProvider? time = null)
        : this((type, payload) => sender.Send(type, payload), timeout, time)
    {
    }

    /// <summary>Test seam: capture what would go to the frontend.</summary>
    internal SecretConsentService(Action<string, object> send, TimeSpan? timeout = null, TimeProvider? time = null)
    {
        _send = send;
        _timeout = timeout ?? DefaultTimeout;
        _time = time ?? TimeProvider.System;
    }

    internal int PendingCount => _pending.Count;

    public Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct) =>
        AskAsync(connectionKey, names, "lend", null, ct);

    public Task<SecretConsentAnswer> AskStoreAsync(string connectionKey, IReadOnlyList<string> names, IReadOnlyList<string> replacing,
        CancellationToken ct) => AskAsync(connectionKey, names, "store", replacing, ct);

    public Task<SecretConsentAnswer> AskDeliveryAsync(string connectionKey, IReadOnlyList<string> names, string delivery,
        CancellationToken ct) => AskAsync(connectionKey, names, "delivery", null, ct, delivery);

    public Task<SecretConsentAnswer> AskTerminalAsync(SecretTerminalQuestion question, CancellationToken ct) =>
        AskAsync("local", question.Names, question.Kind, question.Replacing, ct, question.Delivery, question);

    private async Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, string kind,
        IReadOnlyList<string>? replacing, CancellationToken ct, string? delivery = null, SecretTerminalQuestion? terminal = null)
    {
        var id = "secret-consent-" + Guid.NewGuid().ToString("N");
        var pending = new Pending(new TaskCompletionSource<SecretConsentAnswer>(TaskCreationOptions.RunContinuationsAsynchronously),
            connectionKey, names, _time.GetUtcNow() + _timeout, kind, replacing, delivery, terminal);
        _pending[id] = pending;
        try
        {
            Announce(id, pending);
            return await pending.Answer.Task.WaitAsync(_timeout, _time, ct);
        }
        catch (TimeoutException)
        {
            return SecretConsentAnswer.NotNow;
        }
        catch (OperationCanceledException)
        {
            return SecretConsentAnswer.NotNow;
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _send("secret:consentClosed", new { correlationId = id });
        }
    }

    /// <summary>The frontend's answer. An unknown id (answered already, expired) is ignored.</summary>
    public void HandleAnswer(JsonElement payload)
    {
        var id = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("correlationId", out var c) ? c.GetString() : null;
        var raw = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("answer", out var a) ? a.GetString() : null;
        if (id is null || !_pending.TryGetValue(id, out var pending)) return;
        var answer = Parse(raw);
        // Each question has its own answers: a lend question cannot be answered "store", nor the reverse.
        var belongs = answer switch
        {
            SecretConsentAnswer.AllowHost or SecretConsentAnswer.AllowOnce => pending.Kind == "lend",
            SecretConsentAnswer.Store => pending.Kind == "store",
            SecretConsentAnswer.Change => pending.Kind is "delivery" or "hook" or "folder" or "restore",
            _ => true,
        };
        if (!belongs) answer = SecretConsentAnswer.NotNow;
        pending.Answer.TrySetResult(answer);
    }

    /// <summary>Puts every open question back on screen, for a page that mounted after it was asked.</summary>
    public void ReplayPending()
    {
        foreach (var (id, pending) in _pending) Announce(id, pending);
    }

    internal static SecretConsentAnswer Parse(string? answer) => answer switch
    {
        "allow-host" => SecretConsentAnswer.AllowHost,
        "allow-once" => SecretConsentAnswer.AllowOnce,
        "deny" => SecretConsentAnswer.Deny,
        "store" => SecretConsentAnswer.Store,
        "change" => SecretConsentAnswer.Change,
        _ => SecretConsentAnswer.NotNow,
    };

    private void Announce(string id, Pending pending) => _send("secret:consentRequested", new
    {
        correlationId = id,
        connectionKey = pending.ConnectionKey,
        names = pending.Names,
        kind = pending.Kind,
        replacing = pending.Replacing ?? [],
        delivery = pending.Delivery,
        terminal = pending.Terminal is { } t ? new
        {
            processId = t.ProcessId,
            stores = (t.Stores ?? []).Select(s => new { name = s.Name, aliases = s.Aliases, scopes = s.Scopes, delivery = s.Delivery, description = s.Description }),
            command = t.Command,
            timeoutSeconds = t.TimeoutSeconds,
            folder = t.Folder,
            currentFolder = t.CurrentFolder,
            adoptsRecoveryKey = t.AdoptsRecoveryKey,
        } : null,
        timeoutMs = (long)Math.Max(0, (pending.Deadline - _time.GetUtcNow()).TotalMilliseconds),
    });
}
