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
}

/// <summary>Asks the user whether secrets that reach a host only through <c>hosts:*</c> may go there.</summary>
internal interface ISecretConsentAsker
{
    Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct);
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

    private sealed record Pending(TaskCompletionSource<SecretConsentAnswer> Answer, string ConnectionKey,
        IReadOnlyList<string> Names, DateTimeOffset Deadline);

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

    public async Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct)
    {
        var id = "secret-consent-" + Guid.NewGuid().ToString("N");
        var pending = new Pending(new TaskCompletionSource<SecretConsentAnswer>(TaskCreationOptions.RunContinuationsAsynchronously),
            connectionKey, names, _time.GetUtcNow() + _timeout);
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
        pending.Answer.TrySetResult(Parse(raw));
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
        _ => SecretConsentAnswer.NotNow,
    };

    private void Announce(string id, Pending pending) => _send("secret:consentRequested", new
    {
        correlationId = id,
        connectionKey = pending.ConnectionKey,
        names = pending.Names,
        timeoutMs = (long)Math.Max(0, (pending.Deadline - _time.GetUtcNow()).TotalMilliseconds),
    });
}
