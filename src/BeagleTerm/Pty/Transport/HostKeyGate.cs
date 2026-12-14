using System.Collections.Concurrent;
using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>What a server presented as its host key, in the words a person checks it by.</summary>
public sealed record HostKeyFacts(string Result, string KeyType, string Fingerprint)
{
    /// <summary><c>ssh-ed25519 SHA256:q3Zk…</c>, the form <c>ssh-keygen -lf</c> and OpenSSH's own prompt print.</summary>
    public string Display => $"{KeyType} SHA256:{Fingerprint}";

    internal static HostKeyFacts From(HostAuthenticationContext ctx)
    {
        var key = ctx.ConnectionInfo.ServerKey.Key;
        return new HostKeyFacts(ctx.KnownHostResult.ToString().ToLowerInvariant(), key.Type, key.SHA256FingerPrint);
    }
}

/// <summary>
/// Host keys the person has looked at and said to trust, for the next connect to that host. A
/// typed host's first connect does not trust its key on sight (<see cref="HostKeyGate"/>): the
/// connection test shows the fingerprint, and Trust puts it here. The connect that follows
/// accepts exactly that key, and Tmds.Ssh records it in known_hosts after the login — the same
/// recording a trust-on-first-use connect makes, now with the person's yes in front of it.
/// <para>
/// In memory and short-lived on purpose: it is a yes to one connect, not a second known_hosts.
/// Keyed by the fingerprint, so a different key presented after the click is not covered.
/// </para>
/// </summary>
internal static class HostKeyApprovals
{
    internal static TimeSpan Lifetime { get; set; } = TimeSpan.FromMinutes(15);
    internal const int MaxEntries = 64;
    internal static TimeProvider Clock { get; set; } = TimeProvider.System;

    private static readonly ConcurrentDictionary<string, DateTimeOffset> Approved = new(StringComparer.Ordinal);

    private static string Key(string host, int port, string fingerprint)
        => $"{host.ToLowerInvariant()}|{port}|{fingerprint}";

    public static void Approve(string host, int port, string fingerprint)
    {
        var now = Clock.GetUtcNow();
        foreach (var (k, until) in Approved)
            if (until <= now) Approved.TryRemove(k, out _);
        if (Approved.Count >= MaxEntries)
            foreach (var k in Approved.OrderBy(e => e.Value).Take(Approved.Count - MaxEntries + 1).Select(e => e.Key).ToList())
                Approved.TryRemove(k, out _);
        Approved[Key(host, port, fingerprint)] = now + Lifetime;
    }

    public static bool IsApproved(string host, int port, string fingerprint)
        => Approved.TryGetValue(Key(host, port, fingerprint), out var until) && until > Clock.GetUtcNow();

    internal static void ClearForTests() => Approved.Clear();
}

/// <summary>
/// The host-key decision for one connect. A host a <c>~/.ssh/config</c> Host block names keeps
/// trust-on-first-use (the block is the person's own statement about the host); a host typed by
/// hand — an address, a name no block knows — has its first key refused until the person trusts
/// it (<see cref="HostKeyApprovals"/>). A changed or revoked key is always refused. What was
/// refused is kept (<see cref="Refused"/>) so the failure can name the fingerprint.
/// </summary>
internal sealed class HostKeyGate(string host, int port, bool askOnUnknown)
{
    public string Host { get; } = host;
    public int Port { get; } = port;
    public bool AskOnUnknown { get; } = askOnUnknown;

    /// <summary>The key this gate refused, or null.</summary>
    public HostKeyFacts? Refused { get; private set; }

    /// <summary>The decision, apart from the library: accept a first-seen key unless it must be asked about and was not approved.</summary>
    internal static bool Allows(KnownHostResult result, bool askOnUnknown, bool approved)
        => result == KnownHostResult.Unknown && (!askOnUnknown || approved);

    public ValueTask<bool> Decide(HostAuthenticationContext ctx, CancellationToken ct)
    {
        var facts = HostKeyFacts.From(ctx);
        var ok = Allows(ctx.KnownHostResult, AskOnUnknown,
            HostKeyApprovals.IsApproved(Host, Port, facts.Fingerprint));
        if (!ok) Refused = facts;
        return ValueTask.FromResult(ok);
    }

    /// <summary>The hint a refused key adds to the failure: what was presented and what to do.</summary>
    public string? RefusalHint() => Refused switch
    {
        null => null,
        { Result: "unknown" } r =>
            $"this host is new to this computer and its key is {r.Display}; check it, then choose Trust in the connection test",
        { } r =>
            $"the key this host presents ({r.Display}) is not the one recorded for it; it may have been reinstalled, or someone may be in the way — confirm the key with whoever runs the host before you trust it",
    };
}
