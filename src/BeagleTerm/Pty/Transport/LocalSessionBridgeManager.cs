using BeagleTerm.App;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Manages the single local SessionServer bridge. Implements ISessionBridgeManager
/// so local sessions can be routed through the bridge using the same BridgeSessionContext
/// pattern as workspace and WSL sessions.
/// </summary>
public sealed class LocalSessionBridgeManager : ISessionBridgeManager, IDisposable
{
    private LocalSessionBridge? _bridge;
    private readonly SemaphoreSlim _createLock = new(1, 1);
    private int _disposed;

#pragma warning disable CS0067 // Required by ISessionBridgeManager interface
    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
#pragma warning restore CS0067
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

    /// <summary>
    /// True when a local bridge has been successfully created and is available.
    /// </summary>
    public bool IsAvailable => Volatile.Read(ref _bridge) is not null;

    public ISessionBridge? CurrentBridge => Volatile.Read(ref _bridge);

    /// <summary>
    /// Attempts to start the local SessionServer and create the bridge.
    /// Returns true on success, false if the server could not be started.
    /// </summary>
    public async Task<bool> TryInitializeAsync(CancellationToken ct = default)
    {
        await _createLock.WaitAsync(ct);
        try
        {
            if (_bridge is not null)
                return true;

            var bridge = await LocalSessionBridge.TryCreateAsync(ct);
            if (bridge is null)
                return false;

            bridge.Disconnected += OnBridgeDisconnected;
            _bridge = bridge;
            DiagnosticLog.Log("[LocalSessionBridgeManager] Local bridge initialized");
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalSessionBridgeManager] Initialization failed: {ex.Message}");
            return false;
        }
        finally
        {
            _createLock.Release();
        }
    }

    public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
        CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
    {
        if (Volatile.Read(ref _disposed) == 1)
            throw new ObjectDisposedException(nameof(LocalSessionBridgeManager));

        var bridge = Volatile.Read(ref _bridge);
        if (bridge is not null)
            return bridge;

        // Get-OR-CREATE: actually create the bridge if absent (matches the WSL/Workspace
        // manager contract). Previously this threw, so the first local session failed unless
        // someone had separately called TryInitializeAsync.
        if (await TryInitializeAsync(ct))
        {
            bridge = Volatile.Read(ref _bridge);
            if (bridge is not null)
                return bridge;
        }

        throw new InvalidOperationException(
            "Local SessionServer bridge is not available (failed to start the local session server)");
    }

    public void RemoveBridge(TransportConfig config)
    {
        var bridge = Interlocked.Exchange(ref _bridge, null);
        if (bridge is not null)
        {
            bridge.Disconnected -= OnBridgeDisconnected;
            bridge.Dispose();
        }
    }

    private void OnBridgeDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        DiagnosticLog.Log($"[LocalSessionBridgeManager] Bridge disconnected: {e.Reason}");

        var bridge = Interlocked.Exchange(ref _bridge, null);
        if (bridge is not null)
        {
            bridge.Disconnected -= OnBridgeDisconnected;
            bridge.Dispose();
        }

        BridgeReconnectFailed?.Invoke(this,
            new SessionBridgeReconnectFailedEventArgs("local",
                e.Exception ?? new IOException("Local bridge disconnected")));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        var bridge = Interlocked.Exchange(ref _bridge, null);
        if (bridge is not null)
        {
            bridge.Disconnected -= OnBridgeDisconnected;
            bridge.Dispose();
        }

        _createLock.Dispose();
    }
}
