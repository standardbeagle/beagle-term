using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Secrets;

/// <summary>
/// Lends the user's secrets to every host this window is connected to (docs/design/secrets/SPEC.md
/// §5.2). The vault lives in the LOCAL daemon; the bridges to remote daemons live here, in the GUI
/// backend — so this is the one place that can carry a lease from one to the other.
/// </summary>
/// <remarks>
/// <para>
/// Each send is the whole answer for that host (<c>replace: true</c>), so a secret whose scope no
/// longer covers the host, or that was deleted, is forgotten there by the same message that renews
/// the rest. Policy is the local daemon's (<c>secret.leasesFor</c> applies it); nothing here decides
/// which secret may go where.
/// </para>
/// <para>
/// The local daemon is never lent to: it leases its own <c>local</c> secrets from its vault. While
/// the window is closed nothing is renewed, and a remote host keeps what it holds until the lease
/// expires — which is the point of a lease.
/// </para>
/// </remarks>
internal sealed class SecretBroker : IDisposable
{
    /// <summary>Renewal well inside the daemon's default 12h lease.</summary>
    internal static readonly TimeSpan RenewEvery = TimeSpan.FromHours(4);

    private readonly Func<CancellationToken, Task<ISessionBridge>> _vault;
    private readonly ConcurrentDictionary<ISessionBridge, string> _hosts = new(ReferenceEqualityComparer.Instance);
    private readonly Timer _renew;
    private int _disposed;

    public SecretBroker(Func<CancellationToken, Task<ISessionBridge>> vaultBridge)
    {
        _vault = vaultBridge;
        _renew = new Timer(_ => _ = RefreshAllAsync(), null, RenewEvery, RenewEvery);
    }

    /// <summary>How many remote bridges are being lent to (diagnostics, tests).</summary>
    internal int HostCount => _hosts.Count;

    /// <summary>
    /// A bridge to a session server is up. Idempotent per bridge object — a reconnect builds a new
    /// bridge, and that one is lent to afresh. Never throws, never blocks the caller.
    /// </summary>
    public void OnBridgeConnected(ISessionBridge bridge, TransportConfig config)
    {
        var key = config.ConnectionKey;
        if (string.IsNullOrEmpty(key) || string.Equals(key, "local", StringComparison.OrdinalIgnoreCase)) return;
        if (!_hosts.TryAdd(bridge, key)) return;
        _ = LendAsync(bridge, key, CancellationToken.None);
    }

    /// <summary>The vault changed: every connected host gets its new answer.</summary>
    public Task RefreshAllAsync(CancellationToken ct = default) =>
        Task.WhenAll(_hosts.ToArray().Select(h => LendAsync(h.Key, h.Value, ct)));

    private async Task LendAsync(ISessionBridge bridge, string connectionKey, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        try
        {
            var vault = await _vault(ct);
            var answer = await vault.SendRequestAsync("secret.leasesFor", new { connectionKey }, ct);
            if (answer.Error is { } vaultError)
            {
                // An older local daemon (MethodNotFound) or no vault on this computer: nothing to lend.
                DiagnosticLog.Log($"[SecretBroker] no leases for {connectionKey}: {vaultError.Code}");
                return;
            }
            var leases = answer.Result is { } r && r.TryGetProperty("leases", out var l) && l.ValueKind == JsonValueKind.Array
                ? l
                : JsonSerializer.SerializeToElement(Array.Empty<object>());
            var lent = await bridge.SendRequestAsync("secret.lease", new { leases, replace = true }, ct);
            if (lent.Error is { } hostError)
            {
                // A host running a build from before secrets: it keeps nothing, which is the safe failure.
                DiagnosticLog.Log($"[SecretBroker] {connectionKey} did not take leases: {hostError.Code}");
                return;
            }
            DiagnosticLog.Log($"[SecretBroker] lent {leases.GetArrayLength()} secret(s) to {connectionKey}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A bridge that cannot carry a request is gone; the reconnect that replaces it is
            // wired (and lent to) as a new bridge. Never the exception's message: it may quote params.
            _hosts.TryRemove(bridge, out _);
            DiagnosticLog.Log($"[SecretBroker] lending to {connectionKey} failed: {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _renew.Dispose();
        _hosts.Clear();
    }
}
