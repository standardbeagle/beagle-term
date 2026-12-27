using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The <see cref="SessionBridgeReconnectFailedEventArgs.LastException"/> of a reconnect that did
/// not fail: the user disconnected the host while the loop was running. Consumers that report a
/// lost link (a PTY transport's "reconnect gave up") must release quietly on this instead —
/// the host's own <c>Disconnected</c> state already says what happened.
/// </summary>
public sealed class ReconnectAbandonedException : OperationCanceledException
{
    public ReconnectAbandonedException(string key)
        : base($"The connection to {key} was disconnected while it was reconnecting")
    {
    }
}

/// <summary>
/// A request for a destination that already has a live connection, asking for an authentication
/// policy that connection was not made under. The message is composed by the manager from policy
/// names and the host label only, so it is safe to show.
/// </summary>
public sealed class ConnectionPolicyConflictException : Exception
{
    public ConnectionPolicyConflictException(string message) : base(message) { }
}

/// <summary>
/// Shared connection-manager skeleton for the remote transports
/// (<see cref="WorkspaceConnectionManager"/> over SSH, <see cref="WslConnectionManager"/> over
/// wsl.exe). Sibling of <see cref="RemoteConnectionBase"/>, which does the same job one layer
/// down for the connections themselves.
///
/// Owns the bookkeeping that was duplicated between the two managers: the connection /
/// connect-lock / reconnect-task / in-progress-CTS registries, the get-or-create connect-lock
/// double-check dance, <see cref="CancelConnect"/>, the exponential-backoff reconnect loop
/// (1s, 2s, 4s, 8s, 16s, then <see cref="MaxBackoffMs"/>, bounded by
/// <see cref="MaxReconnectAttempts"/>), the disconnect → reconnect trigger, and disposal.
///
/// <para><b>The two transports are NOT feature-equivalent, and this class must not level them
/// down.</b> SSH has a strictly richer reconnect path (BeagleTrace emits, a publish-under-the-
/// connect-lock race guard, a per-attempt Failed→Reconnecting remap, a BootstrapFailed event, its
/// own reconnect-CTS registry with own-bookkeeping-only teardown, PasswordProvider, and manual
/// CancelReconnect/TriggerReconnect/Disconnect). WSL is deliberately leaner. Every one of those
/// extras is reached through a <c>virtual</c> hook below whose default is the lean behaviour, so
/// SSH overrides what it needs and WSL inherits nothing it did not already have. Characterized by
/// <c>RemoteConnectionManagerAsymmetryTests</c>.</para>
///
/// <para>Conversely, the invariants that MUST hold for both — the backoff schedule, the attempt
/// ceiling, the ordering of the reconnect-success events, the connect-lock discipline — are side
/// effects of single methods here, so neither subclass can drift from them by editing itself.</para>
/// </summary>
/// <typeparam name="TConn">The transport's connection type.</typeparam>
/// <typeparam name="TConfig">The transport's config record.</typeparam>
public abstract partial class RemoteConnectionManagerBase<TConn, TConfig> : ISessionBridgeManager, IDisposable
    where TConn : RemoteConnectionBase
    where TConfig : TransportConfig
{
    /// <summary>Ceiling for the exponential reconnect backoff.</summary>
    protected const int MaxBackoffMs = 30_000;

    /// <summary>
    /// The reconnect ramp: attempts that may do everything a first connect may. Generous for a VPN-first
    /// product: ~31s ramp + 25×30s ≈ 13min. After it the host is AWAY, and is probed attach-only with no
    /// end while something needs it (<see cref="HostNeeded"/>); with nothing to say so, the loop fails.
    /// </summary>
    protected const int MaxReconnectAttempts = 30;

    /// <summary>
    /// The one definition of the reconnect backoff schedule: 1s, 2s, 4s, 8s, 16s, then capped
    /// at <see cref="MaxBackoffMs"/>. Both transports run on this; neither redefines it.
    /// </summary>
    internal static int BackoffDelayMs(int attempt) =>
        attempt <= 5 ? 1000 * (1 << (attempt - 1)) : MaxBackoffMs;

    /// <summary>
    /// The clock the reconnect loop waits out its backoff on. The system clock in production; a
    /// test substitutes one so a loop's ordering can be driven without sleeping the real 1s, 2s,
    /// ... schedule, which stays <see cref="BackoffDelayMs"/>'s alone.
    /// </summary>
    internal TimeProvider BackoffTime { get; set; } = TimeProvider.System;

    /// <summary>
    /// Reads the <c>BEAGLE_CONNECT_TIMEOUT_SECONDS</c> override, falling back to the caller's
    /// per-transport default. The env var is shared; the fallbacks are NOT (see
    /// <see cref="ConnectTimeout"/>).
    /// </summary>
    internal static TimeSpan ReadConnectTimeoutEnv(TimeSpan fallback)
    {
        var raw = Environment.GetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS");
        if (!string.IsNullOrEmpty(raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0 && seconds < 600)
        {
            return TimeSpan.FromSeconds(seconds);
        }
        return fallback;
    }

    /// <summary>Live connections, keyed by <see cref="BuildKey"/>.</summary>
    protected ConcurrentDictionary<string, TConn> Connections { get; } = new();

    /// <summary>In-flight reconnect loops, keyed by connection key.</summary>
    protected ConcurrentDictionary<string, Task> ReconnectTasks { get; } = new();

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectLocks = new();

    // Every initial connect for a key that a cancel must reach: the one bootstrapping AND each one
    // queued behind it on the per-key connect lock. It held only the bootstrapping one, registered
    // after the lock was taken, so a cancel left the queued connects untouched — the moment the
    // cancelled one released the lock, the next began a fresh bootstrap the user had just asked to
    // stop. Each entry is removed by its own connect on the way out.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<CancellationTokenSource, byte>> _inProgressCts = new();

    // The connect deadline of the bootstrap currently running for each key (initial or reconnect
    // attempt — both run under the per-key connect lock, so there is at most one). A SUSPENDED
    // deadline is how a connection says "a person is being asked"; IsAwaitingUser reads it.
    private readonly ConcurrentDictionary<string, ConnectDeadline> _activeDeadlines = new();

    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    /// <summary>True once <see cref="Dispose"/> has run.</summary>
    protected bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    /// <summary>Cancelled when the manager is disposed; every reconnect loop links to it.</summary>
    protected CancellationToken DisposeToken => _disposeCts.Token;

    /// <summary>
    /// Asked before a connect (initial or reconnect) restarts a session server that is SERVING,
    /// which ends every PTY session and agent chat it holds. Handed to every connection this
    /// manager builds. The GUI assigns one that asks the user; when nobody has assigned one the
    /// answer is NO — the daemon stays and the client attaches to the older build — because a
    /// default of "yes" in front of a real user is precisely the silent restart the question
    /// exists to prevent. Headless callers that want the old behaviour assign
    /// <see cref="Utilities.AllowServerReplacement.Instance"/> explicitly.
    /// </summary>
    public Utilities.IServerReplacementConfirmer? ReplacementConfirmer { get; set; }

    private int _attachOnly;

    /// <summary>
    /// What every connection this manager builds may do to its host (<see cref="RemoteConnectPolicy"/>).
    /// <see cref="RemoteConnectPolicy.Full"/> until <see cref="RestrictToAttachOnly"/>, which cannot be undone:
    /// a process that is only ever to attach (the web host) says so once, at start, and nothing later in it can
    /// widen that by accident. Every connect path — the first connect, a reconnect attempt, a join — builds its
    /// connection through here, so there is no path that deploys behind it.
    /// </summary>
    public RemoteConnectPolicy ConnectPolicy =>
        Volatile.Read(ref _attachOnly) == 1 ? RemoteConnectPolicy.AttachOnly : RemoteConnectPolicy.Full;

    /// <summary>Makes this manager attach-only for the rest of its life (<see cref="ConnectPolicy"/>).</summary>
    public void RestrictToAttachOnly() => Interlocked.Exchange(ref _attachOnly, 1);

    /// <summary>A new connection for <paramref name="key"/>, which may do what <paramref name="policy"/> says.</summary>
    private TConn NewConnection(string key, TConfig config, RemoteConnectPolicy policy)
    {
        SetupWatch.Stop(key); // this connect asks the same question, and answers it
        _configs[key] = config;
        var connection = CreateConnection(key, config);
        connection.ConnectPolicy = policy;
        connection.MayInstall = () => InstallWithoutAsking || _installAllowed.ContainsKey(key);
        return connection;
    }

    // ---- the first install on a host -----------------------------------------------------------------

    /// <summary>Hosts the user agreed to put the session server on, until it is there (<see cref="SetInstallAllowed"/>).</summary>
    private readonly ConcurrentDictionary<string, byte> _installAllowed = new(StringComparer.Ordinal);

    /// <inheritdoc cref="ISessionBridgeManager.InstallWithoutAsking"/>
    public bool InstallWithoutAsking { get; set; }

    /// <inheritdoc cref="ISessionBridgeManager.SetInstallAllowed"/>
    public bool SetInstallAllowed(string connectionKey, bool allowed)
    {
        if (string.IsNullOrEmpty(connectionKey) || !_configs.ContainsKey(connectionKey)) return false;
        if (allowed) _installAllowed[connectionKey] = 0;
        else _installAllowed.TryRemove(connectionKey, out _);
        return true;
    }

    /// <inheritdoc cref="ISessionBridgeManager.PlainTerminal"/>
    public IReadOnlyList<string>? PlainTerminal(string connectionKey) =>
        !string.IsNullOrEmpty(connectionKey) && _configs.TryGetValue(connectionKey, out var config) ? HostTerminal.Plain(config) : null;

    // ---- hosts waiting for something to be installed ------------------------------------------------

    private readonly ConcurrentDictionary<string, TConfig> _configs = new(StringComparer.Ordinal);
    private HostSetupWatch? _setupWatch;

    private HostSetupWatch SetupWatch => LazyInitializer.EnsureInitialized(ref _setupWatch, () => new HostSetupWatch(
        AskHostSetupAsync, key => HostSetupResolved?.Invoke(this, key), () => BackoffTime,
        m => App.DiagnosticLog.Log($"[{LogPrefix}] {m}")));

    /// <inheritdoc cref="ISessionBridgeManager.HostSetupResolved"/>
    public event EventHandler<string>? HostSetupResolved;

    /// <summary>Test seam: whether <paramref name="key"/> is being asked about.</summary>
    internal bool IsWatchingSetup(string key) => _setupWatch?.IsWatching(key) == true;

    /// <summary>Stops asking whether <paramref name="key"/> is set up. True when it was being asked.</summary>
    protected bool StopSetupWatch(string key)
    {
        var watched = IsWatchingSetup(key);
        _setupWatch?.Stop(key);
        return watched;
    }

    /// <summary>Starts the watch when <paramref name="ex"/> says the host lacks something. An attach-only manager has its own caller's retries.</summary>
    private void WatchSetup(string key, Exception? ex)
    {
        if (ex is ConnectionFailedException { Reason: ConnectionFailureReason.HostSetupNeeded } failure
            // No install turns a Windows computer into a Linux one, and a first install waits for the user: nothing to ask the host.
            && failure.Setup?.Kind is not (HostSetupKind.WindowsHost or HostSetupKind.FirstInstall)
            && ConnectPolicy == RemoteConnectPolicy.Full && !IsDisposed && !IsDetachedByUser(key))
            SetupWatch.Start(key);
    }

    private async Task<Exception?> AskHostSetupAsync(string key, CancellationToken ct)
    {
        if (IsDetachedByUser(key) || IsDisposed) { _setupWatch?.Stop(key); throw new OperationCanceledException(); }
        if (!_configs.TryGetValue(key, out var config)) throw new OperationCanceledException();
        var connection = CreateConnection(key, config);
        connection.ConnectPolicy = RemoteConnectPolicy.AttachOnly;
        connection.Disconnected -= OnConnectionDisconnected; // never published: its end is nobody's reconnect
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ConnectTimeout);
        try
        {
            await BootstrapAsync(connection, budget.Token, null).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { return ex; }
        finally { connection.Dispose(); }
    }

    /// <summary>The confirmer a new connection is given: the assigned one, else refuse.</summary>
    protected Utilities.IServerReplacementConfirmer EffectiveReplacementConfirmer
        => ReplacementConfirmer ?? Utilities.RefuseServerReplacement.Instance;

    /// <inheritdoc cref="ISessionBridgeManager.OlderServerAttached"/>
    public event EventHandler<OlderServerAttachedEventArgs>? OlderServerAttached;

    /// <inheritdoc cref="ISessionBridgeManager.EarlyBuildAttached"/>
    public event EventHandler<EarlyBuildAttachedEventArgs>? EarlyBuildAttached;

    /// <inheritdoc cref="ISessionBridgeManager.EarlyBuilds"/>
    public IReadOnlyDictionary<string, Utilities.EarlyBuildMark> EarlyBuilds => Connections
        .Where(c => c.Value.EarlyBuild is not null && IsConnected(c.Value))
        .ToDictionary(c => c.Key, c => c.Value.EarlyBuild!, StringComparer.Ordinal);

    private void ReportEarlyBuild(string key, TConn connection)
    {
        if (connection.EarlyBuild is not { } mark) return;
        try { EarlyBuildAttached?.Invoke(this, new EarlyBuildAttachedEventArgs(key, mark)); }
        catch (Exception ex) { Console.Error.WriteLine($"[{LogPrefix}] EarlyBuildAttached handler failed for {key}: {ex.Message}"); }
    }

    /// <summary>
    /// Keys whose NEXT connect has the version question approved, because the user asked for the
    /// replacement themselves (<see cref="ReplaceOlderServer"/>). Consumed by the connect it was
    /// meant for.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _replaceApproved = new();

    /// <summary>
    /// Hands a connection built for <paramref name="key"/> a confirmer that approves the version
    /// question, when the user has just asked for the replacement. Every other question (an
    /// unrecognised health reply, an unreachable relay) still goes to the real confirmer: the
    /// click approved replacing an older build, not killing a daemon for any other reason.
    /// </summary>
    private void ApplyReplaceApproval(string key, TConn connection)
    {
        if (_replaceApproved.TryRemove(key, out _))
        {
            connection.ReplacementConfirmer = new ApprovedVersionReplacement(connection.ReplacementConfirmer);
            // An upgrade the user was told keeps everything running may only BE a live upgrade (RemoteConnectionBase.LiveUpgradeOnly).
            connection.LiveUpgradeOnly = _liveOnly.TryRemove(key, out _);
        }
    }

    /// <summary>Keys whose approved replace may only be a live upgrade: a refusal keeps the server and asks (<see cref="AutoLiveUpgrade"/>).</summary>
    private readonly ConcurrentDictionary<string, byte> _liveOnly = new();

    /// <summary>Keys with an automatic upgrade in progress (one at a time per key: a reconnect storm starts one).</summary>
    private readonly ConcurrentDictionary<string, byte> _autoUpgrades = new();

    /// <summary>
    /// The builds an upgrade ran between without coming through, by key, whoever asked for it. A swap that takes the connection with
    /// it leaves the host on the old build, so the reconnect that follows would start the same upgrade again, and again after that
    /// one. It is offered instead, until an upgrade comes through or either build is another. Asking for one and cancelling it changes
    /// nothing here.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string? Server, string? Build)> _triedUpgrades = new();

    internal const string TriedAlready = "the upgrade was tried, and the host still runs the older version";

    private bool UpgradeWasTried(string key, Utilities.OlderServerNotice notice)
        => _triedUpgrades.TryGetValue(key, out var tried) && tried == (notice.RemoteVersion, notice.LocalVersion);

    /// <summary>The older servers the user chose to keep (<see cref="CancelPendingReplace"/>): an upgrade that has not begun does not.</summary>
    private readonly KeptServers _kept = new();

    /// <summary>Keys whose server is being replaced as the user asked: that replace follows a refusal up when it is over.</summary>
    private readonly ConcurrentDictionary<string, byte> _upgrading = new();

    /// <inheritdoc cref="ISessionBridgeManager.LiveUpgradeStatusChanged"/>
    public event EventHandler<LiveUpgradeStatusEventArgs>? LiveUpgradeStatusChanged;

    private void RaiseLiveUpgradeStatus(string key, LiveUpgradePhase phase, Utilities.OlderServerNotice notice, string? detail)
    {
        try { LiveUpgradeStatusChanged?.Invoke(this, new LiveUpgradeStatusEventArgs(key, phase, notice.RemoteVersion, notice.LocalVersion, detail)); }
        catch (Exception ex) { Console.Error.WriteLine($"[{LogPrefix}] LiveUpgradeStatusChanged handler failed for {key}: {ex.Message}"); }
    }

    /// <summary>
    /// A connect found the key's server on an older build and attached without asking
    /// (<see cref="Utilities.ServerReplacementAnswer.UpgradeLiveIfNoImpact"/>): upgrade it live when nothing would be cut
    /// off, ask when something would (<see cref="AutoLiveUpgrade"/>).
    /// </summary>
    /// <param name="afterRefusal">The user agreed to it already and the server refused: only a refusal over a save is tried again.</param>
    private void StartAutoUpgrade(string key, TConn attached, Utilities.OlderServerNotice notice, bool afterRefusal = false)
    {
        if (IsDisposed || ConnectPolicy == RemoteConnectPolicy.AttachOnly || !_autoUpgrades.TryAdd(key, 0)) return;
        var config = GetConfig(attached);
        void Log(string m) => Console.Error.WriteLine($"[{LogPrefix}] {m}");
        var gone = false;
        var decided = false; // upgraded, replaced or left for later: what the run was for is settled
        var failed = false; // tried, and the host is still on the old build
        var followed = attached; // the connection the last wait for chats began on
        var steps = new AutoLiveUpgradeSteps(
            key, attached.HostLabel, notice.RemoteVersion, notice.LocalVersion,
            Preview: (live, ct) => PreviewReplaceAsync(key, ct, live),
            UpgradeLiveOnly: async ct =>
            {
                // Kept after the go-ahead, while it was asked again what would be cut off. The end of this run offers the server.
                if (_kept.IsKept(key, notice)) return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Failed);
                decided = true;
                _triedUpgrades[key] = (notice.RemoteVersion, notice.LocalVersion);
                _liveOnly[key] = 0;
                _replaceApproved[key] = 0;
                TConn made;
                // Asked of the connection the replace made, which may be lost again by now.
                try { made = (TConn)await ReplaceBridgeAsync(config, ct).ConfigureAwait(false); }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    failed = true;
                    return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Failed, "the host could not be reconnected after the upgrade");
                }
                finally
                {
                    _replaceApproved.TryRemove(key, out _);
                    _liveOnly.TryRemove(key, out _);
                }
                // The host was marked to keep its early build while this upgrade waited: the connect left the server as it is.
                // Nothing was tried, so the upgrade is free to run once the mark ends.
                if (made.EarlyBuild is not null)
                {
                    _triedUpgrades.TryRemove(key, out _);
                    return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Failed, "the host keeps an early build for now");
                }
                var now = made.OlderServer;
                // Refused: it answered and goes on serving. Asking again is the sequence's to decide.
                if (now is null or { LiveUpgradeRefused: true }) _triedUpgrades.TryRemove(key, out _);
                if (now is null) return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Upgraded);
                // Not upgraded: the old server is still there.
                failed = !now.LiveUpgradeRefused;
                return new LiveUpgradeAttempt(now.LiveUpgradeRefused ? LiveUpgradeAttemptOutcome.Refused : LiveUpgradeAttemptOutcome.Failed,
                    now.UpgradeFailure);
            },
            Replace: (mode, liveOnly) => (decided = true) &&
                Connections.TryGetValue(key, out var current) && StartReplace(key, current, mode, liveOnly),
            Later: () =>
            {
                decided = true;
                // Kept, as a decline or an unanswered question always was: the tab and the header offer the replace.
                if (Connections.TryGetValue(key, out var current) && current.OlderServer is { } kept)
                {
                    var shown = kept.Answer == Utilities.ServerReplacementAnswer.UpgradeLiveIfNoImpact
                        ? kept with { Answer = Utilities.ServerReplacementAnswer.Declined } : kept;
                    try { OlderServerAttached?.Invoke(this, new OlderServerAttachedEventArgs(key, shown)); }
                    catch (Exception ex) { Log($"OlderServerAttached handler failed for {key}: {ex.Message}"); }
                    // A when-idle replace the user chose earlier and the daemon still holds goes on being waited for.
                    if (!_idleWaits.ContainsKey(key)) ResumeIdleWait(key, current);
                }
            },
            Confirmer: EffectiveReplacementConfirmer,
            Status: (phase, detail) => RaiseLiveUpgradeStatus(key, phase, notice, detail),
            Log: Log)
        {
            WaitForChats = (askAfter, ct) =>
            {
                decided = false; // a refusal before this settled nothing: it waits again
                if (Connections.TryGetValue(key, out var current)) followed = current;
                return WaitForChatsAsync(key, notice, askAfter, () => decided = true, ct);
            },
            CancelPlan = async ct =>
            {
                if (!Connections.TryGetValue(key, out var current)) return;
                _ownPlans.TryGetValue(key, out var plan);
                await ShutdownNegotiation.GiveUpAsync((m, a, t) => current.SendRequestAsync(m, a, t), plan, "the upgrade does not come now", ct)
                    .ConfigureAwait(false);
                if (plan is not null) _ownPlans.TryRemove(new KeyValuePair<string, string>(key, plan)); // only now: one that failed is told again
            },
            Kept = () => _kept.IsKept(key, notice),
            StillOlder = () => !_kept.IsKept(key, notice)
                && !(gone |= !Connections.TryGetValue(key, out var current) || current.OlderServer is null),
        };
        _ = Task.Run(async () =>
        {
            try
            {
                await (afterRefusal ? AutoLiveUpgrade.RetryAfterRefusalAsync(steps, _disposeCts.Token)
                    : AutoLiveUpgrade.RunAsync(steps, _disposeCts.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log($"{key}: the automatic upgrade failed: {ex.Message}"); }
            finally { _autoUpgrades.TryRemove(key, out _); }
            // Reconnected just as this ended: that connect found this one still registered and left the upgrade to it.
            // The same when it lost the connection while it waited for the chats: the server still holds their queues for it.
            // And when its attempt failed: that connect offers the older server now.
            // Kept by the user: a plan that this announced just then is ended too, and the server is offered.
            if (!Connections.TryGetValue(key, out var now)) return;
            if (_kept.IsKept(key, notice)) TellServerIsKept(key, now, late: true);
            else if ((gone || failed || (!decided && !ReferenceEquals(now, followed)))
                && now.OlderServer is { Answer: Utilities.ServerReplacementAnswer.UpgradeLiveIfNoImpact })
                ReportOlderServer(key, now);
        });
    }

    /// <summary>
    /// An automatic upgrade waiting for working chats (<see cref="AutoLiveUpgradeSteps.WaitForChats"/>): the daemon's
    /// until-idle live plan, registered as this key's idle wait so "Upgrade now" (<see cref="ReplaceOlderServer"/>) tells
    /// the daemon to proceed and the window's Cancel ends it — the same controls as a when-idle replace the user chose.
    /// It replaces nothing itself: the automatic upgrade does, after checking again what it would cut.
    /// </summary>
    /// <param name="cancelled">Called when the window's Cancel ended the wait.</param>
    private async Task<ShutdownNegotiation.IdleWaitOutcome> WaitForChatsAsync(string key, Utilities.OlderServerNotice notice, TimeSpan askAfter, Action cancelled, CancellationToken ct)
    {
        if (!Connections.TryGetValue(key, out var attached)) return ShutdownNegotiation.IdleWaitOutcome.Abandoned;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        // A replace the user already chose is waiting on this host: it decides, not this.
        if (!_idleWaits.TryAdd(key, cts)) { cts.Dispose(); return ShutdownNegotiation.IdleWaitOutcome.Abandoned; }
        try
        {
            // Kept while it was asked what would be cut off: there was no wait to end yet. A choice made from here on ends this one.
            if (_kept.IsKept(key, notice)) return ShutdownNegotiation.IdleWaitOutcome.Abandoned;
            return await ShutdownNegotiation.WaitUntilIdleAsync((m, a, t) => attached.SendRequestAsync(m, a, t),
                ShutdownNegotiation.AutomaticReason, null,
                m => Console.Error.WriteLine($"[{LogPrefix}] {key}: {m}"), cts.Token,
                liveUpgrade: RemoteConnectionBase.LiveUpgradeEnabled, askAfter: askAfter, onPlan: id => _ownPlans[key] = id).ConfigureAwait(false);
        }
        finally
        {
            if (cts.IsCancellationRequested && !ct.IsCancellationRequested && !_disposeCts.IsCancellationRequested) cancelled();
            _idleWaits.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
            // A Cancel that took it out of the map first cancels a disposed source, which it tolerates.
            cts.Dispose();
        }
    }

    private sealed class ApprovedVersionReplacement(Utilities.IServerReplacementConfirmer inner)
        : Utilities.IServerReplacementConfirmer
    {
        public Task<bool> ConfirmReplaceAsync(
            string connectionKey, Utilities.ServerReplacementContext context, CancellationToken ct)
            => context.Question == Utilities.ServerReplacementQuestion.VersionMismatch
                ? Task.FromResult(true)
                : inner.ConfirmReplaceAsync(connectionKey, context, ct);

        public Task<Utilities.ServerReplacementAnswer> AskReplaceAsync(
            string connectionKey, Utilities.ServerReplacementContext context, CancellationToken ct)
            => context.Question == Utilities.ServerReplacementQuestion.VersionMismatch
                ? Task.FromResult(Utilities.ServerReplacementAnswer.Approved)
                : inner.AskReplaceAsync(connectionKey, context, ct);

        public void ReplacementPerformed(string connectionKey, Utilities.ServerReplacementQuestion question)
            => inner.ReplacementPerformed(connectionKey, question);
    }

    /// <inheritdoc cref="ISessionBridgeManager.OlderServerReplacing"/>
    public event EventHandler<OlderServerAttachedEventArgs>? OlderServerReplacing;

    /// <summary>
    /// The when-idle waits in progress, by key: what <see cref="CancelPendingReplace"/> ends, and what stops a second wait
    /// (a resume on reconnect, a second click) from starting beside the first.
    /// </summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _idleWaits = new();

    /// <summary>
    /// The Drain → Replace → Continue flows this manager's replaces move through, and the requests held while a host drains
    /// (<see cref="ReplaceFlows"/>). Process-wide by default, like the managers; a test gives its own.
    /// </summary>
    public ReplaceFlows Flows { get; set; } = ReplaceFlows.Default;

    /// <summary>The plan this window started on a host, by key: the only one it may end when its upgrade does not come (a plan's id is unique).</summary>
    private readonly ConcurrentDictionary<string, string> _ownPlans = new();

    /// <summary>
    /// The server refused a replacement that was to be a live upgrade: over a save it is tried again by itself, else the older server is
    /// offered. A no-op for a key whose automatic upgrade is still at work, and for one that was upgraded.
    /// </summary>
    private void FollowRefusal(string key)
    {
        if (!Connections.TryGetValue(key, out var attached) || attached.OlderServer is not { LiveUpgradeRefused: true } refused) return;
        if (_kept.IsKept(key, refused)) ReportOlderServer(key, attached, actOnAnswer: false);
        else StartAutoUpgrade(key, attached, refused, afterRefusal: true);
    }

    private Action<string?, int, int, bool> DrainReporter(string key, CancellationToken waiting) => (plan, working, needsInput, legacy) =>
    {
        // An answer read as the user kept the server is not a new drain (an older daemon's has no plan id to tell it by).
        if (!waiting.IsCancellationRequested) Flows.Drain(key, plan, working, needsInput, legacy);
    };

    /// <summary>
    /// Raises <see cref="OlderServerAttached"/> for a connection that just came up on an older server. A connect whose
    /// question was answered "replace when idle" / "replace after a warning" starts that replace instead (once —
    /// <paramref name="actOnAnswer"/> is false for the report that follows a cancelled wait). Either way a when-idle
    /// replace the DAEMON still holds is picked up again: the GUI restarted, or the bridge it waited on broke.
    /// </summary>
    private void ReportOlderServer(string key, TConn connection, bool actOnAnswer = true)
    {
        if (connection.OlderServer is not { } notice)
        {
            // Upgraded. A host that keeps an early build says nothing about its older server.
            if (connection.EarlyBuild is null) _kept.Forget(key);
            return;
        }
        // The answer the user gave in this very connect counts, not an earlier choice to keep the server.
        var asked = actOnAnswer && notice.Answer is Utilities.ServerReplacementAnswer.ReplaceWhenIdle or Utilities.ServerReplacementAnswer.ReplaceAfterWarning;
        if (actOnAnswer && !asked && _kept.TakeUntold(key, notice))
        {
            TellServerIsKept(key, connection, late: true);
            return;
        }
        var kept = !asked && _kept.IsKept(key, notice);
        // Refused a moment ago: not offered as a restart before it is known why. Whoever asked for the upgrade follows it up.
        if (actOnAnswer && !kept && notice.LiveUpgradeRefused && ConnectPolicy != RemoteConnectPolicy.AttachOnly)
        {
            if (!_upgrading.ContainsKey(key)) FollowRefusal(key);
            return;
        }
        // Nobody was asked: upgrade it live if that cuts nothing off, else ask what to do. Not while a replace the user
        // already chose is waiting on this host (its own flow decides), and never twice at once.
        if (notice.Answer == Utilities.ServerReplacementAnswer.UpgradeLiveIfNoImpact)
        {
            var tried = UpgradeWasTried(key, notice);
            if (actOnAnswer && !tried && !kept && !_idleWaits.ContainsKey(key))
            {
                StartAutoUpgrade(key, connection, notice);
                return;
            }
            if (_autoUpgrades.ContainsKey(key)) return;
            notice = notice with { Answer = Utilities.ServerReplacementAnswer.Declined, UpgradeFailure = tried ? TriedAlready : null };
        }
        if (asked)
        {
            var mode = notice.Answer == Utilities.ServerReplacementAnswer.ReplaceWhenIdle ? ServerReplaceMode.WhenIdle : ServerReplaceMode.Warned;
            if (StartReplace(key, connection, mode)) return;
        }
        try { OlderServerAttached?.Invoke(this, new OlderServerAttachedEventArgs(key, notice)); }
        catch (Exception ex) { Console.Error.WriteLine($"[{LogPrefix}] OlderServerAttached handler failed for {key}: {ex.Message}"); }
        // Not the plan the user is taking back just now.
        if (!kept && !_idleWaits.ContainsKey(key)) ResumeIdleWait(key, connection);
    }

    /// <inheritdoc cref="ISessionBridgeManager.ReplaceOlderServer"/>
    public bool ReplaceOlderServer(string connectionKey, ServerReplaceMode mode = ServerReplaceMode.Warned)
    {
        if (IsDisposed || string.IsNullOrEmpty(connectionKey)) return false;
        if (!Connections.TryGetValue(connectionKey, out var existing) || existing.OlderServer is null)
            return false;
        return StartReplace(connectionKey, existing, mode);
    }

    private bool StartReplace(string connectionKey, TConn attached, ServerReplaceMode mode, bool liveOnly = false)
    {
        // Live-only only when asked for: a user's own Replace now keeps the historical live-then-restart swap.
        if (liveOnly) _liveOnly[connectionKey] = 0;
        else _liveOnly.TryRemove(connectionKey, out _);
        // Replacing a server is the user's act at the computer; an attach-only manager never does it.
        if (IsDisposed || ConnectPolicy == RemoteConnectPolicy.AttachOnly) return false;
        _kept.Forget(connectionKey); // asked for: an earlier choice to keep the server is over
        var config = GetConfig(attached);
        void Log(string m) => Console.Error.WriteLine($"[{LogPrefix}] {connectionKey}: {m}");

        if (mode == ServerReplaceMode.WhenIdle)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            // One wait per key: a second "when idle" joins the one already waiting.
            if (!_idleWaits.TryAdd(connectionKey, cts)) { cts.Dispose(); return true; }
            _ = Task.Run(async () =>
            {
                ShutdownNegotiation.IdleWaitOutcome outcome;
                try
                {
                    outcome = await ShutdownNegotiation.WaitUntilIdleAsync(
                        (m, a, t) => attached.SendRequestAsync(m, a, t), "replaced by a newer build", null, Log, cts.Token,
                        onDrain: DrainReporter(connectionKey, cts.Token), liveUpgrade: RemoteConnectionBase.LiveUpgradeEnabled,
                        onPlan: id => _ownPlans[connectionKey] = id, askUnsaved: true).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { outcome = ShutdownNegotiation.IdleWaitOutcome.Abandoned; }
                catch (Exception ex) { Log($"waiting for idle failed: {ex.Message}"); outcome = ShutdownNegotiation.IdleWaitOutcome.Abandoned; }
                await FinishIdleWaitAsync(connectionKey, attached, config, cts, outcome).ConfigureAwait(false);
            });
            return true;
        }

        // "Replace now" while the host drains: the user confirmed stopping its terminals, so the daemon's until-idle plan
        // proceeds at once, and the drain's own wait carries the replace out (one path, not two racing replaces).
        if (_idleWaits.ContainsKey(connectionKey))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await attached.SendRequestAsync("server.announceShutdown",
                        new { action = "replace", reason = "replaced by a newer build", immediately = true,
                            liveUpgrade = RemoteConnectionBase.LiveUpgradeEnabled }, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Log($"replacing now during the drain failed: {ex.GetType().Name}"); }
            });
            return true;
        }

        _replaceApproved[connectionKey] = 0;
        _ = Task.Run(async () =>
        {
            _upgrading[connectionKey] = 0;
            try
            {
                // Every terminal on the host is warned first, and the daemon says when to go (its deadline, or every
                // terminal idle, or the user's Replace now). `Immediately` is the force behaviour, and an older daemon
                // that cannot warn is replaced as before. A cancelled shutdown keeps the server the user was told is older.
                if (mode != ServerReplaceMode.Immediately
                    && !await ShutdownNegotiation.WaitForGoAheadAsync(attached, "replaced by a newer build", null, Log, CancellationToken.None,
                        liveUpgrade: RemoteConnectionBase.LiveUpgradeEnabled, onPlan: id => _ownPlans[connectionKey] = id, resumes: true).ConfigureAwait(false))
                {
                    ReportOlderServer(connectionKey, attached, actOnAnswer: false);
                    return;
                }
                await ReplaceAsAskedAsync(connectionKey, attached, config).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // ReplaceBridgeAsync hands a failed replacement to the reconnect loop, whose
                // state reaches the tab; this is only the log line.
                Console.Error.WriteLine($"[{LogPrefix}] Replacing the older session server on {connectionKey} failed: {ex.Message}");
            }
            finally
            {
                // Never left armed for a connect the user did not ask for.
                _replaceApproved.TryRemove(connectionKey, out _);
                _upgrading.TryRemove(connectionKey, out _);
            }
            FollowRefusal(connectionKey);
        });
        return true;
    }

    /// <summary>A when-idle wait the daemon holds, picked up on a connection that did not start it.</summary>
    private void ResumeIdleWait(string connectionKey, TConn attached)
    {
        if (IsDisposed) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        if (!_idleWaits.TryAdd(connectionKey, cts)) { cts.Dispose(); return; }
        var config = GetConfig(attached);
        _ = Task.Run(async () =>
        {
            ShutdownNegotiation.IdleWaitOutcome? outcome;
            try
            {
                outcome = await ShutdownNegotiation.ResumeUntilIdleAsync((m, a, t) => attached.SendRequestAsync(m, a, t), null,
                    m => Console.Error.WriteLine($"[{LogPrefix}] {connectionKey}: {m}"), cts.Token,
                    onDrain: DrainReporter(connectionKey, cts.Token)).ConfigureAwait(false);
            }
            catch (Exception) { outcome = ShutdownNegotiation.IdleWaitOutcome.Abandoned; }
            if (outcome is null)
            {
                // Nothing to resume: the slot goes quietly, and nothing is reported (the older-server notice already was).
                if (_idleWaits.TryRemove(new KeyValuePair<string, CancellationTokenSource>(connectionKey, cts))) cts.Dispose();
                return;
            }
            await FinishIdleWaitAsync(connectionKey, attached, config, cts, outcome.Value, reportKeep: false).ConfigureAwait(false);
        });
    }

    private async Task FinishIdleWaitAsync(string connectionKey, TConn attached, TConfig config, CancellationTokenSource cts,
        ShutdownNegotiation.IdleWaitOutcome outcome, bool reportKeep = true)
    {
        var mine = _idleWaits.TryRemove(new KeyValuePair<string, CancellationTokenSource>(connectionKey, cts));
        var cancelled = cts.IsCancellationRequested;
        cts.Dispose();
        // Cancelled from here (CancelPendingReplace), or superseded: whoever ended it reports.
        if (!mine || cancelled) return;
        switch (outcome)
        {
            case ShutdownNegotiation.IdleWaitOutcome.Replace:
                _replaceApproved[connectionKey] = 0;
                _upgrading[connectionKey] = 0;
                try
                {
                    await ReplaceAsAskedAsync(connectionKey, attached, config).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[{LogPrefix}] Replacing the older session server on {connectionKey} failed: {ex.Message}");
                }
                finally
                {
                    _replaceApproved.TryRemove(connectionKey, out _);
                    _upgrading.TryRemove(connectionKey, out _);
                }
                FollowRefusal(connectionKey);
                break;
            case ShutdownNegotiation.IdleWaitOutcome.Keep:
                // The user kept the older server (the plan was cancelled): the host is offered again, and what the drain
                // held starts on it now.
                Flows.Cancel(connectionKey);
                ReportOlderServer(connectionKey, attached, actOnAnswer: false);
                break;
            case ShutdownNegotiation.IdleWaitOutcome.Abandoned:
                // Never a go-ahead. The daemon still holds the plan; the next connection resumes it. One that came before this wait
                // had noticed the loss found it still waiting, and left the plan to it.
                if (Connections.TryGetValue(connectionKey, out var next) && !ReferenceEquals(next, attached)
                    && next.OlderServer is { } older && !_kept.IsKept(connectionKey, older))
                    ResumeIdleWait(connectionKey, next);
                break;
        }
    }

    /// <summary>The replace the user asked for. One that loses the connection is not followed by an automatic one (<see cref="_triedUpgrades"/>).</summary>
    private async Task ReplaceAsAskedAsync(string key, TConn attached, TConfig config)
    {
        // Taken back after the go-ahead, before anything was replaced.
        if (attached.OlderServer is { } asked && _kept.IsKept(key, asked))
        {
            ReportOlderServer(key, attached, actOnAnswer: false);
            return;
        }
        Flows.Replace(key);
        RaiseReplacing(key, attached);
        if (attached.OlderServer is { } older) _triedUpgrades[key] = (older.RemoteVersion, older.LocalVersion);
        var made = (TConn)await ReplaceBridgeAsync(config).ConfigureAwait(false);
        if (made.OlderServer is null or { LiveUpgradeRefused: true }) _triedUpgrades.TryRemove(key, out _);
        // The new daemon is up: what the drain held starts on it.
        Flows.Continue(key);
    }

    private void RaiseReplacing(string key, TConn connection)
    {
        if (connection.OlderServer is not { } notice) return;
        try { OlderServerReplacing?.Invoke(this, new OlderServerAttachedEventArgs(key, notice)); }
        catch (Exception ex) { Console.Error.WriteLine($"[{LogPrefix}] OlderServerReplacing handler failed for {key}: {ex.Message}"); }
    }

    /// <inheritdoc cref="ISessionBridgeManager.CancelPendingReplace"/>
    public bool CancelPendingReplace(string connectionKey, string? planId = null)
    {
        if (IsDisposed || string.IsNullOrEmpty(connectionKey)) return false;
        // Every manager is asked: a host that is away is this one's when it reconnects it, or had an upgrade waiting there.
        var away = !Connections.TryGetValue(connectionKey, out var attached)
            && (_reconnectCts.ContainsKey(connectionKey) || _idleWaits.ContainsKey(connectionKey) || _ownPlans.ContainsKey(connectionKey));
        // Before anything else: a go-ahead or a connect that comes now finds the choice made.
        if (attached?.OlderServer is { } older) _kept.Keep(connectionKey, older);
        else if (away) _kept.KeepWhileAway(connectionKey);
        var waited = _idleWaits.TryRemove(connectionKey, out var cts);
        if (waited)
        {
            try { cts!.Cancel(); } catch (ObjectDisposedException) { }
        }
        // Held work starts on the old daemon: its plan is being cancelled below (a held request that races the cancel is
        // refused once more, and looks again soon: ReplaceFlows.RetryAfterEnd).
        Flows.Cancel(connectionKey);
        // The daemon's plan goes too, whoever started it (a wait this GUI lost on a restart is still the daemon's).
        if (attached is not null) TellServerIsKept(connectionKey, attached, late: false, planId);
        else if (away) TellNextConnection(connectionKey);
        return waited || away || attached is not null;
    }

    /// <summary>A connection that came while the choice was being recorded may have looked for it too early. Any later one finds it.</summary>
    private void TellNextConnection(string key)
    {
        if (Connections.TryGetValue(key, out var now) && now.OlderServer is { } notice && _kept.TakeUntold(key, notice))
            TellServerIsKept(key, now, late: true);
    }

    /// <summary>Ends the plan to replace this server and offers the server again. One that cannot be reached is told on the next connection.</summary>
    /// <param name="late">Chosen before this connection: only a replace is ended, not a stop that somebody asked for since.</param>
    /// <param name="shownPlan">The plan the user was shown when they chose, if they were.</param>
    private void TellServerIsKept(string key, TConn attached, bool late, string? shownPlan = null) => _ = Task.Run(async () =>
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ShutdownNegotiation.KeepServerAsync((m, a, t) => attached.SendRequestAsync(m, a, t),
                _ownPlans.TryGetValue(key, out var plan) ? plan : null, late, timeout.Token, shownPlan).ConfigureAwait(false);
            if (plan is not null) _ownPlans.TryRemove(new KeyValuePair<string, string>(key, plan));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"[{LogPrefix}] {key}: cancelling the pending replace on the daemon failed: {ex.GetType().Name}");
            _kept.CouldNotTell(key);
            if (!Connections.TryGetValue(key, out var now) || !ReferenceEquals(now, attached))
            {
                TellNextConnection(key);
                return;
            }
        }
        ReportOlderServer(key, attached, actOnAnswer: false);
    });

    /// <inheritdoc cref="ISessionBridgeManager.PreviewReplaceAsync"/>
    public Task<System.Text.Json.JsonElement?> PreviewReplaceAsync(string connectionKey, CancellationToken ct)
        => PreviewReplaceAsync(connectionKey, ct, live: true);

    /// <param name="live">False: what a stop-and-restart would end (a live upgrade that was refused falls back to one).</param>
    internal async Task<System.Text.Json.JsonElement?> PreviewReplaceAsync(string connectionKey, CancellationToken ct, bool live)
    {
        if (IsDisposed || string.IsNullOrEmpty(connectionKey) || !Connections.TryGetValue(connectionKey, out var attached)) return null;
        try
        {
            // The deploy tries a live upgrade first unless it is switched off: the daemon answers what THAT would cut off.
            var reply = await attached.SendRequestAsync("server.shutdownPreview",
                new { liveUpgrade = live && RemoteConnectionBase.LiveUpgradeEnabled }, ct).ConfigureAwait(false);
            if (!reply.IsError && reply.Result is { } preview) return preview.Clone();
            // A daemon that predates the preview: the same answer, from what it can say.
            var list = await attached.SendRequestAsync("process.listActivity", null, ct).ConfigureAwait(false);
            if (list.IsError || list.Result is not { } rows) return null;
            return System.Text.Json.JsonSerializer.SerializeToElement(LegacyPreview.FromActivity(rows).Wire());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[{LogPrefix}] {connectionKey}: asking what a replace would end failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Fired when a connection is re-established after a drop.</summary>
    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;

    /// <inheritdoc cref="ISessionBridgeManager.BridgeConnected"/>
    public event EventHandler<SessionBridgeConnectedEventArgs>? BridgeConnected;

    // A listener's fault is not the connection's: the connect it was told of has succeeded.
    private void RaiseBridgeConnected(TConfig config, TConn connection)
    {
        try { BridgeConnected?.Invoke(this, new SessionBridgeConnectedEventArgs(config, connection)); }
        catch (Exception ex) { Console.Error.WriteLine($"[{LogPrefix}] A BridgeConnected listener failed: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// Fired when a reconnect loop ends with no bridge and no successor: its attempts are
    /// exhausted, it was cancelled with nothing taking over, or the user disconnected the host
    /// (then <see cref="SessionBridgeReconnectFailedEventArgs.LastException"/> is a
    /// <see cref="ReconnectAbandonedException"/> and no Failed state accompanies it). Never fired
    /// for a loop a newer reconnect replaced, or one cut short by disposal.
    /// </summary>
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

    // --- Required transport hooks -------------------------------------------

    /// <summary>Prefix used in the shared Console.Error diagnostics (the manager's type name).</summary>
    protected abstract string LogPrefix { get; }

    /// <summary>
    /// Hard deadline for the initial bootstrap. Deliberately NOT unified — the defaults differ
    /// per transport (SSH 120s, WSL 180s) because a cold WSL2 distro pays a full systemd boot
    /// before its first stage can even start. Both read the same
    /// <c>BEAGLE_CONNECT_TIMEOUT_SECONDS</c> override via <see cref="ReadConnectTimeoutEnv"/>.
    /// See the overrides for the per-transport stage budgets they have to cover.
    /// </summary>
    public abstract TimeSpan ConnectTimeout { get; set; }

    /// <summary>Message for the <see cref="IOException"/> used when no attempt ever failed loudly.</summary>
    protected abstract string ReconnectFailedMessage { get; }

    /// <summary>Stable per-connection identity (SSH "user@host:port", WSL distro name).</summary>
    protected abstract string BuildKey(TConfig config);

    /// <summary>
    /// Builds a connection for the initial-connect path AND wires its
    /// <c>Disconnected</c> handler to <see cref="OnConnectionDisconnected"/>.
    /// The subscription is deliberately left in the subclass: the event-subscription lint
    /// (<c>tools/lint/event-subscription-allowlist.txt</c>) is keyed on file + normalized
    /// subscription text, and these per-connection subscriptions are already allowlisted there
    /// against their own transport's file with a paired <c>-=</c>.
    /// </summary>
    protected abstract TConn CreateConnection(string key, TConfig config);

    /// <summary>Runs the transport's bootstrap. Wrapped by the shared deadline + stage timer.</summary>
    protected abstract Task BootstrapAsync(TConn connection, CancellationToken ct,
        IProgress<ConnectionProgress>? progress);

    /// <summary>True when the connection's own state enum says it is usable.</summary>
    protected abstract bool IsConnected(TConn connection);

    /// <summary>The config a connection was built from (used to drive its reconnect loop).</summary>
    protected abstract TConfig GetConfig(TConn connection);

    /// <summary>
    /// Fired on every connection state transition: connecting, connected, reconnecting,
    /// disconnected, failed. One event for every transport: it used to be declared once per
    /// subclass, so a subscriber had to know each concrete manager to hear all of them.
    /// </summary>
    public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

    protected void RaiseConnectionStateChanged(ConnectionStateChangedEventArgs e)
        => ConnectionStateChanged?.Invoke(this, e);

    // --- Reconnect controls (defaults = the lean/WSL behaviour) -------------
    //
    // On the manager interface so a caller holding a connection key never has to know which
    // transport owns it. The defaults are what a manager with no user-driven reconnect loop
    // does; SSH overrides TriggerReconnect. Stopping and leaving a host are one rule for both.

    /// <summary>
    /// A user-requested reconnect of <paramref name="connectionKey"/>. True means this manager
    /// owns the key and has restarted the connection itself, so the caller must not acquire a
    /// bridge. The default restarts nothing: it cancels an in-progress bootstrap — which holds the
    /// per-key connect lock a retry would otherwise wait behind — and returns false, leaving the
    /// caller to acquire the bridge afresh. An AWAY host is the exception: that connect would join a loop
    /// that may only attach, so the loop starts over with its full attempts, which a person asked for.
    /// </summary>
    public virtual bool TriggerReconnect(string connectionKey)
    {
        ReleaseUserDetach(connectionKey);
        CancelConnect(connectionKey);
        if (AskedFor(connectionKey)) return true;
        SayConnectedIfSo(connectionKey);
        return false;
    }

    /// <summary>
    /// Says Connected again for a host that is. The caller's connect finds that connection and raises nothing, so a tab
    /// that had missed the word kept showing "reconnecting" however often the user pressed Reconnect.
    /// </summary>
    private void SayConnectedIfSo(string key)
    {
        // Under the gate a drop's new loop and a Disconnect speak under: either comes after this, or is seen here.
        lock (_sayGate)
            if (!IsDisposed && !IsDetachedByUser(key) && Connections.TryGetValue(key, out var live) && IsUsable(live))
                RaiseConnectionStateChanged(new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Connected));
    }

    /// <summary>
    /// Keys the user disconnected (<see cref="Disconnect"/>) and has not come back to, each with the id of the
    /// disconnect that holds it. A connect to one is refused (<see cref="ConnectionFailureReason.DetachedByUser"/>)
    /// until the user asks for the host: <see cref="TriggerReconnect"/>, or <see cref="OpenedByUser"/>.
    ///
    /// <para>
    /// Disconnect used to cancel the connect and the reconnect loop and stop there, so the very next
    /// <c>GetOrCreateAsync</c> for the key connected again. Something always made one: a tab's
    /// rebind after its daemon went away, a command's session-manager-gone retry, an
    /// <c>sm:connect</c> already in flight when the user clicked. With another window replacing the
    /// host's daemon every few seconds, the "disconnected" host was back, redeploying, within
    /// milliseconds of the click, and kept at it until the app was quit.
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _userDetached = new(StringComparer.Ordinal);

    /// <summary>Whether the user disconnected <paramref name="connectionKey"/> and has not reconnected it.</summary>
    public bool IsDetachedByUser(string connectionKey) => _userDetached.ContainsKey(connectionKey);

    /// <summary>Lifts a user's disconnect: the key may be connected again. For the reconnect controls.</summary>
    protected void ReleaseUserDetach(string connectionKey) => _userDetached.TryRemove(connectionKey, out _);

    /// <inheritdoc cref="ISessionBridgeManager.DisconnectedByUser"/>
    public IReadOnlyDictionary<string, string> DisconnectedByUser => _userDetached;

    /// <inheritdoc cref="ISessionBridgeManager.OpenedByUser"/>
    public bool OpenedByUser(string connectionKey, IReadOnlyCollection<string> seenDisconnects)
    {
        HostOpened?.Invoke(connectionKey);
        return _userDetached.TryGetValue(connectionKey, out var held) && seenDisconnects.Contains(held)
           // By value: a disconnect pressed since the read holds under another id, and stays.
           && _userDetached.TryRemove(new KeyValuePair<string, string>(connectionKey, held));
    }

    /// <inheritdoc cref="ISessionBridgeManager.HostOpened"/>
    public Action<string>? HostOpened { get; set; }

    /// <inheritdoc cref="ISessionBridgeManager.ConnectAgain"/>
    public bool ConnectAgain(string connectionKey)
    {
        if (IsDisposed || IsDetachedByUser(connectionKey) || !_configs.TryGetValue(connectionKey, out var config)) return false;
        _ = Task.Run(async () =>
        {
            try { await GetOrCreateAsync(config).ConfigureAwait(false); }
            catch (Exception ex) { Console.Error.WriteLine($"[{LogPrefix}] Reconnect of {connectionKey} failed: {ex.Message}"); }
        });
        return true;
    }

    private void ThrowIfDetachedByUser(string key)
    {
        if (_userDetached.ContainsKey(key))
            throw new ConnectionFailedException(
                ConnectionFailureReason.DetachedByUser,
                detail: $"Refused a connect to {key}: the user disconnected it and has not asked for it again",
                host: key);
    }

    /// <summary>
    /// Gives up on the reconnect loop for the key: it ends at once and reports the failure in full
    /// (Failed, the transport extra, <see cref="BridgeReconnectFailed"/>), which is the terminal
    /// answer everything waiting on the key needs. Shared by every transport.
    ///
    /// <para>
    /// This was SSH-only, on the grounds that WSL is the lean transport — and the lean default
    /// was a no-op, so a WSL reconnect loop (minutes then, no end now) could not be stopped
    /// by anything short of quitting the app. Anything that can run that long must be
    /// cancellable by the person waiting on it; that outranks leanness for this one control. The
    /// rest of WSL's lean behaviour (no per-attempt events, its verify budgets) is untouched.
    /// </para>
    /// </summary>
    public virtual void CancelReconnect(string connectionKey)
    {
        // A yes to the first install ends with the attempts it was given for.
        if (!string.IsNullOrEmpty(connectionKey)) _installAllowed.TryRemove(connectionKey, out _);
        CancelReconnectLoop(connectionKey, LoopCancel.GaveUp);
        StopSetupWatch(connectionKey);
    }

    /// <summary>
    /// A deliberate disconnect of the key, with no reconnect to follow: holds the key
    /// (<see cref="IsDetachedByUser"/>), cancels a connect still in flight, abandons the reconnect loop (its waiters
    /// are released without a failure, see <see cref="IsReconnectAbandoned"/>), evicts and disposes the connection,
    /// and reports <c>Disconnected</c>. One rule for every transport: SSH had its own copy, which never held the key,
    /// so the next background connect brought the host back.
    /// <para>
    /// The resolver addresses every manager with every key, so it acts on a host this manager has served, whatever
    /// that host is doing now. It used to ask for something live to end, and a link that had just dropped has nothing:
    /// its connection is out of the registry and its loop is not started yet. The press then did nothing, and the loop
    /// brought back the host the user had left.
    /// </para>
    /// </summary>
    public void Disconnect(string connectionKey, string? disconnectId = null)
    {
        if (IsDisposed || string.IsNullOrEmpty(connectionKey)) return;

        // Held BEFORE anything is cancelled: a connect queued behind the lock, one that wins its race with the
        // cancel, or a drop about to start its loop must already find the key held (ConnectUnderLockAsync and
        // StartReconnect look again).
        // A second press takes the hold over: an open sent between the two has not seen it.
        var heldBefore = _userDetached.ContainsKey(connectionKey);
        var id = string.IsNullOrEmpty(disconnectId) ? Guid.NewGuid().ToString("N") : disconnectId;
        _userDetached[connectionKey] = id;
        _installAllowed.TryRemove(connectionKey, out _);
        HeldForTests?.Invoke();
        var served = _configs.ContainsKey(connectionKey);
        served |= CancelConnect(connectionKey);
        served |= CancelReconnectLoop(connectionKey, LoopCancel.Disconnected);
        served |= RemoveConnection(connectionKey, () => TraceDisconnect("bridge_dispose", new { connectionKey, reason = "disconnect" }));
        served |= StopSetupWatch(connectionKey);
        OnDisconnectedByUser(connectionKey);
        if (!served)
        {
            if (!heldBefore) _userDetached.TryRemove(new KeyValuePair<string, string>(connectionKey, id));
            if (!ReportsDisconnectOfAnyKey) return;
        }

        // The loop it abandoned raises no state of its own, so without this the host would read
        // "reconnecting" forever with nothing reconnecting it.
        TraceDisconnect("connection_state",
            new { connectionKey, state = nameof(ConnectionStateKind.Disconnected), source = "disconnect" });
        // Not for a host that a Reconnect brought back while this was on its way here. One it is still bringing back is
        // not connected, and how that ends may never be said (the cancel above can have ended it), so this is.
        lock (_sayGate)
        {
            var overtaken = served && !(_userDetached.TryGetValue(connectionKey, out var held) && held == id);
            if (!overtaken || !(Connections.TryGetValue(connectionKey, out var live) && IsUsable(live)))
            {
                if (overtaken) _saidOverConnect[connectionKey] = 0;
                RaiseConnectionStateChanged(
                    new ConnectionStateChangedEventArgs(connectionKey, ConnectionStateKind.Disconnected, disconnectId: id));
            }
        }
        Console.Error.WriteLine($"[{LogPrefix}] Intentionally disconnected {connectionKey}");
    }

    /// <summary>Called by a Disconnect that holds the key and has not cancelled anything yet. Tests park it here.</summary>
    internal Action? HeldForTests { get; set; }

    // Hosts a Disconnect called disconnected although the user had come back. A connect says Connected before it is in the
    // registry, so that word can have come first: the connect says it again once it is there. Written under _sayGate.
    private readonly ConcurrentDictionary<string, byte> _saidOverConnect = new();

    private static void TraceDisconnect(string name, object fields)
    {
        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
            BeagleTrace.Emit(BeagleTrace.Category.Transport, name, fields);
    }

    /// <summary>What else a transport forgets about a host the user disconnected.</summary>
    protected virtual void OnDisconnectedByUser(string connectionKey) { }

    /// <summary>Whether a disconnect of a key this manager never served is reported as Disconnected too (SSH; nothing is held).</summary>
    protected virtual bool ReportsDisconnectOfAnyKey => false;

    // --- The reconnect loop's cancel registry (both transports) ---------------

    /// <summary>Why a reconnect loop was cancelled, which decides what its exit may raise.</summary>
    protected enum LoopCancel
    {
        /// <summary>"Cancel reconnect": nothing takes over, so the loop reports the failure.</summary>
        GaveUp,
        /// <summary>"Reconnect now": a replacement loop owns the key's outcome; this one is silent.</summary>
        Superseded,
        /// <summary>The user disconnected the host: waiters are released, no failure is shown.</summary>
        Disconnected,
    }

    // One CTS per running reconnect loop, so the by-key controls can reach it. Was SSH-only.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();

    // Loops cancelled for a reason other than giving up (see LoopCancel). Keyed by the loop's own
    // CTS, not by connection key: the key belongs to a successor by the time the old loop reads this.
    private readonly ConcurrentDictionary<CancellationTokenSource, LoopCancel> _cancelVerdicts = new();

    /// <param name="why">
    /// What the cancelled loop's exit may raise. <see cref="LoopCancel.Superseded"/> (the caller
    /// is about to start a replacement loop): nothing — see <see cref="IsReconnectSuperseded"/>.
    /// <see cref="LoopCancel.Disconnected"/>: BridgeReconnectFailed only — see
    /// <see cref="IsReconnectAbandoned"/>. <see cref="LoopCancel.GaveUp"/>: the full failure.
    /// Recorded BEFORE the cancel, because cancelling can run the loop's exit inline on this thread.
    /// </param>
    /// <returns>True when a loop was running for the key and was cancelled.</returns>
    protected bool CancelReconnectLoop(string connectionKey, LoopCancel why)
    {
        CancellationTokenSource? cts;
        lock (_sayGate)
        lock (_reconnectGate)
        {
            // Also a loop that was told to stop and has not ended yet: what it still has to say is out of date now.
            var taken = false;
            if (why != LoopCancel.GaveUp && _speaker.TryRemove(connectionKey, out var speaking))
            {
                _cancelVerdicts[speaking] = why;
                taken = true;
            }
            if (!_reconnectCts.TryRemove(connectionKey, out cts)) return taken;
        }

        // Outside the gate: cancelling can run the loop's exit — and its subscribers — inline.
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* the loop ended in the meantime */ }
        return true;
    }

    // Serialises the two registries a reconnect loop lives in — its task (ReconnectTasks) and its
    // CTS (_reconnectCts) — so that "a loop is published" and "a loop can be cancelled" are one
    // step. They used to be two: StartReconnect published the task synchronously and the loop
    // registered its CTS later, on a thread-pool continuation, so a Disconnect or CancelReconnect
    // landing in between found nothing to cancel and the loop went on to reconnect a host the
    // user had left. Never held while cancelling or raising events.
    private readonly object _reconnectGate = new();

    // The loop whose states count for a key: from its start until it ends, is replaced, or the user leaves the host.
    // A loop that was only told to stop keeps its word: Failed, or Connected when it had already succeeded.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _speaker = new();

    // Which loop a task in ReconnectTasks stands for, for as long as it is there.
    private readonly ConcurrentDictionary<Task, CancellationTokenSource> _loopOf = new();

    // Makes "does this loop still speak for the key?" and the state it raises one step, against whoever takes the key
    // from it. They used to be two: a loop that had looked, and was overtaken by all of "Reconnect now" before it
    // spoke, said Reconnecting after its successor's Connected, and the tab showed that for good. Held while the
    // state's subscribers run, so they may call back into the manager but must not wait for another thread. Taken
    // before _reconnectGate, never inside it.
    private readonly object _sayGate = new();

    /// <summary>Raises a reconnect loop's state, unless the key is no longer that loop's to speak for.</summary>
    /// <param name="loop">The loop's own token, which names it.</param>
    private bool Say(string key, CancellationToken loop, ConnectionStateChangedEventArgs state)
    {
        lock (_sayGate)
        {
            lock (_reconnectGate)
                if (IsDisposed || !_speaker.TryGetValue(key, out var speaking) || speaking.Token != loop) return false;
            RaiseConnectionStateChanged(state);
            return true;
        }
    }

    /// <summary>
    /// One reconnect attempt. Returns the now-live connection (which may be one another caller
    /// published concurrently) or null to keep retrying; throws to record an attempt failure.
    /// The surrounding loop — backoff, attempt ceiling, cancellation, and the success/failure
    /// event ordering — belongs to <see cref="ReconnectAsync"/> and is not the subclass's to vary.
    ///
    /// <para>
    /// The attempt itself is one method for every transport. Each manager used to write its own,
    /// and the copies drifted on things neither meant to differ on: WSL reported stage progress
    /// through a posting <see cref="Progress{T}"/>, so a late "reconnecting" could land after
    /// "connected"; it dropped the stage message; it published a connection whose bootstrap
    /// finished in the instant the loop was cancelled; and SSH built its connection by hand, so a
    /// reconnect skipped what <see cref="CreateConnection"/> does. What a transport may vary is
    /// the two hooks below, not the sequence.
    /// </para>
    ///
    /// <para>
    /// The per-key connect lock is held across the WHOLE attempt, not just the publish. The
    /// bootstrap it wraps is not a passive dial: it probes, asks the user whether a serving daemon
    /// may be replaced, kills that daemon by PID and deploys over it. Outside the lock a
    /// user-initiated connect could bootstrap the same host concurrently: two confirmation
    /// dialogs, two kills racing one deploy.
    /// </para>
    /// </summary>
    protected virtual async Task<TConn?> TryReconnectAttemptAsync(string key, TConfig config,
        int attempt, CancellationToken ct)
    {
        // This attempt's own, not asked of the registry: by then the loop may have been cancelled or replaced,
        // and a quiet probe must not become a connect that may deploy.
        var away = attempt > MaxReconnectAttempts;
        var connectLock = GetConnectLock(key);
        await connectLock.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // Someone called GetOrCreateAsync during the reconnect: adopt what they established.
            if (Connections.TryGetValue(key, out var current) && IsUsable(current))
            {
                Console.Error.WriteLine(
                    $"[{LogPrefix}] Connection for {key} already re-established externally, skipping reconnect");
                return current;
            }

            // RunReconnectAttemptAsync owns the budget (handed to the connection so a step that
            // waits on a person can suspend it, and registered so IsAwaitingUser can see it) and
            // the release of a connection that never reaches the registry.
            return await RunReconnectAttemptAsync(key, config, async (connection, deadline, token) =>
            {
                // Which phase is in progress, for the reconnect overlay. Synchronous on purpose:
                // a posted report can be delivered after the Connected that ends the attempt.
                var progress = new SyncProgress<ConnectionProgress>(report =>
                {
                    // A cancelled loop has stopped speaking for this key (see onState below), and an
                    // away host's probe is not news until it connects.
                    if (token.IsCancellationRequested || away) return;
                    Say(key, ct,
                        new ConnectionStateChangedEventArgs(
                            key, ConnectionStateKind.Reconnecting,
                            attempt: attempt, maxAttempts: MaxReconnectAttempts,
                            stage: report.Stage,
                            stageMessage: report.Message));
                });

                await ConnectionTimeout.RunWithDeadlineAsync(
                    connectionKey: key,
                    deadline: deadline,
                    bootstrap: c => BootstrapAsync(connection, c, progress),
                    onState: e =>
                    {
                        // Once the loop is cancelled its attempt no longer reports state: the
                        // wrapper turns the cancel into Failed(Cancelled), and raised AFTER a
                        // deliberate disconnect's Disconnected that left the host showing
                        // "reconnecting" with nothing reconnecting it. Whoever cancelled owns the
                        // key's state now.
                        if (token.IsCancellationRequested || away) return;
                        var forwarded = MapReconnectAttemptState(e, key, attempt);
                        if (forwarded is not null) Say(key, ct, forwarded);
                    },
                    ct: token).ConfigureAwait(false);

                // A bootstrap that completed in the same instant the loop was cancelled must not
                // be published: a deliberate disconnect has already evicted this key (it cancels
                // first, then removes), and a connection published after that would come back
                // connected on a host the user just left. Throwing releases it.
                token.ThrowIfCancellationRequested();

                // Held since before the bootstrap, the lock means nothing can have established a
                // connection for this key meanwhile. A cheap assertion of that, not a race guard.
                if (Connections.TryGetValue(key, out var concurrent) && IsUsable(concurrent))
                    return concurrent;

                switch (PublishEstablished(key, connection, token))
                {
                    case PublishOutcome.Published:
                        OnReconnectAttemptPublished(key, config, connection);
                        return connection;
                    case PublishOutcome.Cancelled:
                        throw new OperationCanceledException(token);
                    default:
                        // Dropped as it was published. This loop is still the key's owner (a drop
                        // that found the entry deferred to it), so it simply tries again; returning
                        // the dead connection reported Connected for a host nothing then reconnected.
                        Console.Error.WriteLine(
                            $"[{LogPrefix}] Connection for {key} dropped as it was re-established; retrying");
                        return null;
                }
            }, ct, away ? RemoteConnectPolicy.AttachOnly : ConnectPolicy).ConfigureAwait(false);
        }
        finally
        {
            connectLock.Release();
        }
    }

    /// <summary>
    /// What the frontend is told about one attempt's own Connected/Failed transitions. The loop
    /// already owns this key's Reconnecting/Connected/Failed events, so the lean default
    /// swallows them all; SSH reshapes a failed attempt into "attempt N of 30 failed".
    /// </summary>
    protected virtual ConnectionStateChangedEventArgs? MapReconnectAttemptState(
        ConnectionStateChangedEventArgs e, string key, int attempt) => null;

    /// <summary>A reconnect attempt just put <paramref name="connection"/> in the registry.</summary>
    protected virtual void OnReconnectAttemptPublished(string key, TConfig config, TConn connection) { }

    // --- Optional hooks (defaults = the lean/WSL behaviour) -----------------

    /// <summary>Wraps the caller's progress reporter before the stage timer sees it.</summary>
    protected virtual IProgress<ConnectionProgress>? WrapConnectProgress(
        string key, IProgress<ConnectionProgress>? progress) => progress;

    /// <summary>State transitions emitted by the initial bootstrap's deadline wrapper.</summary>
    protected virtual void OnBootstrapStateChanged(ConnectionStateChangedEventArgs e)
        => RaiseConnectionStateChanged(e);

    /// <summary>Called after a successful initial bootstrap has been published.</summary>
    protected virtual void OnConnectionEstablished(string key, TConfig config, TConn connection) { }

    /// <summary>
    /// Called when the initial bootstrap fails and the caller did not cancel. SSH uses this for
    /// its BootstrapFailed diagnostics event; WSL has none.
    /// </summary>
    protected virtual void OnBootstrapFailed(string key, TConfig config, Exception ex) { }

    /// <summary>
    /// Called right after a dropped connection is evicted from the registry. The default —
    /// and what every transport wants — is to DISPOSE it.
    ///
    /// <para>A reconnect always builds a brand-new connection (no transport reuses the dropped
    /// instance), so once it is out of the registry nothing else can release it. Skipping the
    /// dispose leaks whatever it holds (an SshClient and its channels, a live <c>wsl.exe</c>
    /// bridge process) and — worse — never runs <c>TeardownBridge</c>, so
    /// <c>SessionBridge.Dispose</c> → <c>CancelAllPending</c> never runs either. On a
    /// watchdog-declared death there is no EOF, so the read loop is still blocked on a live pipe
    /// and its <c>finally</c> (the only other caller of <c>FailAllPending</c>) cannot run:
    /// every in-flight request with a long-lived token then hangs forever.</para>
    ///
    /// <para>This was an SSH-only override for a while and WSL inherited a no-op — which is
    /// precisely the normal WSL death path (<c>wsl.exe --attach</c> does not EOF when the daemon
    /// inside dies). The default lives here so a new transport cannot reintroduce it.</para>
    /// </summary>
    protected virtual void OnConnectionDropped(string? key, TConn connection)
        => connection.Dispose();

    /// <summary>Called after eviction, before the reconnect loop is started.</summary>
    protected virtual void OnBeforeReconnect(string key, TConn connection) { }

    /// <summary>Called at the top of every reconnect attempt, before the state event.</summary>
    protected virtual void OnReconnectAttemptStarting(string key, int attempt) { }

    /// <summary>
    /// Creates the CTS governing one reconnect loop: linked to <see cref="DisposeToken"/>, and
    /// registered so <see cref="CancelReconnect"/> / <see cref="Disconnect"/> can reach it.
    /// Called only by <see cref="StartReconnect"/>, under the registry gate, in the same step that
    /// publishes the loop — it is the sole writer of the registry (tests aside).
    /// </summary>
    protected virtual CancellationTokenSource CreateReconnectCts(string key)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _reconnectCts[key] = cts;
        _speaker[key] = cts;
        return cts;
    }

    /// <summary>
    /// Records an attempt failure. Return the exception to remember as the loop's last failure,
    /// or null to stop retrying (treated as cancellation).
    /// </summary>
    protected virtual Exception? ClassifyAttemptFailure(string key, int attempt, Exception ex)
    {
        if (ex is OperationCanceledException) return null;

        Console.Error.WriteLine(
            $"[{LogPrefix}] Reconnect attempt {attempt} failed for {key}: {ex.Message}");
        return ex;
    }

    /// <summary>Transport-specific extra fired on reconnect success, before BridgeReconnected.</summary>
    protected virtual void OnReconnected(string key, TConn connection) { }

    /// <summary>Transport-specific extra fired on reconnect exhaustion, before BridgeReconnectFailed.</summary>
    protected virtual void OnReconnectFailed(string key, Exception lastException) { }

    /// <summary>
    /// True when a CANCELLED reconnect loop was cancelled because a newer loop for the same key
    /// replaced it. A superseded loop ends silently: its successor owns the key's terminal event,
    /// and a Failed from the old one tombstones every terminal on a host that the new loop goes
    /// on to reconnect. Only a manual restart supersedes (<c>StartReconnect(supersede: true)</c>,
    /// from SSH's TriggerReconnect); WSL has none, so for it this stays false.
    /// </summary>
    protected virtual bool IsReconnectSuperseded(string key, CancellationTokenSource cts)
        => _cancelVerdicts.TryGetValue(cts, out var why) && why == LoopCancel.Superseded;

    /// <summary>
    /// True when a CANCELLED reconnect loop was cancelled by a deliberate disconnect of its host.
    /// That is not a failure and must not be shown as one: the loop raises no Failed state and no
    /// transport extra — the disconnect reports <c>Disconnected</c> itself. It still raises
    /// <see cref="BridgeReconnectFailed"/>, carrying a <see cref="ReconnectAbandonedException"/>,
    /// because that event is the only terminal answer the bridge-level waiters on this key (PTY
    /// transports, an owed session.close, a connect riding the reconnect) will ever get.
    /// </summary>
    protected virtual bool IsReconnectAbandoned(string key, CancellationTokenSource cts)
        => _cancelVerdicts.TryGetValue(cts, out var why) && why == LoopCancel.Disconnected;

    /// <summary>
    /// Tears down THIS loop's bookkeeping. Runs in the loop's <c>finally</c>.
    ///
    /// <para>Only its own. A manual restart may already have cancelled this loop and installed a
    /// fresh CTS for the key; removing "whatever is registered" would strip the new loop's entry
    /// and dispose its live CTS, making it burn every attempt instantly and report failure on a
    /// reachable host. So the CTS is removed by VALUE, in one step. The task entry is removed by
    /// the wrapper that published it (StartReconnect's): a by-key removal here evicted a successor
    /// loop that had already replaced this one.</para>
    /// </summary>
    protected virtual void OnReconnectLoopEnded(string key, CancellationTokenSource cts)
    {
        ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_reconnectCts)
            .Remove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
        cts.Dispose();
    }

    /// <summary>Extra disposal work, run after <see cref="DisposeToken"/> is cancelled.</summary>
    protected virtual void OnDisposing() { }

    // --- Shared plumbing ----------------------------------------------------

    /// <summary>
    /// The per-key connect lock. One bootstrap per connection key at a time — where "bootstrap"
    /// includes the reconnect loop's, because that path probes, asks the user whether a SERVING
    /// daemon may be replaced, kills it by PID and deploys over it. A manager that takes this only
    /// to publish is not serialising the destructive part.
    /// </summary>
    protected SemaphoreSlim GetConnectLock(string key)
        => _connectLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Test seam: the same lock instance <see cref="GetConnectLock"/> hands out, so a test can
    /// hold it and observe that a reconnect attempt waits for it instead of bootstrapping beside
    /// a user-initiated connect.
    /// </summary>
    internal SemaphoreSlim GetConnectLockForTest(string key) => GetConnectLock(key);

    /// <summary>Test seam: the key's reconnect loop, or a completed task when none runs.</summary>
    internal Task ReconnectLoopOf(string key) => ReconnectTasks.TryGetValue(key, out var loop) ? loop : Task.CompletedTask;

    /// <summary>Test seam: one reconnect attempt, exactly as <see cref="ReconnectAsync"/> runs it.</summary>
    internal Task<TConn?> RunOneReconnectAttemptForTestAsync(
        string key, TConfig config, CancellationToken ct)
        => TryReconnectAttemptAsync(key, config, attempt: 1, ct);

    /// <summary>
    /// A connection is only handed out when its transport says it is connected AND its live bridge
    /// has not already closed. The second half is what makes a kill that lands between a bridge's
    /// read-loop exit and the transport's state transition safe: without it the fast path returns
    /// the closed connection and its very next request throws "Session bridge disconnected"
    /// instead of the manager rebuilding.
    /// </summary>
    protected bool IsUsable(TConn connection) => IsConnected(connection) && !connection.IsBridgeClosed;

    /// <summary>
    /// Why the live connection must NOT silently serve <paramref name="requested"/>, or null when
    /// it may. Connections are shared per destination, so a second request for the same
    /// destination used to get the first one's authenticated connection whatever policy it asked
    /// for: a password-only profile ran on a key-file connection. A transport whose configs carry
    /// a policy says when two differ; the default (no policy to differ on) reuses.
    /// </summary>
    protected virtual string? FindReuseConflict(TConfig live, TConfig requested) => null;

    private void ThrowIfReuseConflicts(TConn existing, TConfig requested)
    {
        if (FindReuseConflict(GetConfig(existing), requested) is { } conflict)
            throw new ConnectionPolicyConflictException(conflict);
    }

    /// <summary>
    /// Gets or creates the connection for <paramref name="config"/>. Connections are shared per
    /// key. Thread-safe: the slow path serializes on the per-key connect lock and re-checks.
    /// </summary>
    public async Task<TConn> GetOrCreateAsync(TConfig config, CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null)
    {
        if (IsDisposed) throw new ObjectDisposedException(GetType().Name);

        var key = BuildKey(config);
        ThrowIfDetachedByUser(key);

        // Fast path: already connected.
        if (Connections.TryGetValue(key, out var existing) && IsUsable(existing))
        {
            ThrowIfReuseConflicts(existing, config);
            _installAllowed.TryRemove(key, out _); // another window's yes, for a server that is there by now
            return existing;
        }

        // Slow path: need to connect (one at a time per key). Registered BEFORE the wait for the
        // lock, so CancelConnect reaches this connect while it is still queued behind another.
        using var inProgressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inFlight = _inProgressCts.GetOrAdd(key, _ => new ConcurrentDictionary<CancellationTokenSource, byte>());
        inFlight.TryAdd(inProgressCts, 0);
        try
        {
            if (await TryJoinReconnectAsync(key, config, inProgressCts.Token).ConfigureAwait(false) is { } joined)
                return joined;
            return await ConnectUnderLockAsync(key, config, inProgressCts, ct, progress).ConfigureAwait(false);
        }
        finally
        {
            inFlight.TryRemove(inProgressCts, out _);
        }
    }

    /// <summary>
    /// A host in its reconnect loop is already being brought back. A connect that arrives during
    /// the backoff used to take the free connect lock and run its own bootstrap — and with six
    /// sessions on the host, six requests queued on the lock each re-ran it after the previous
    /// one failed, probing and deploying the host over and over beside the loop. Instead the
    /// caller waits for the loop's next attempt: when it publishes, the caller gets that
    /// connection; when it fails, the caller gets that failure (the host is down — a bootstrap of
    /// its own would have failed the same way). A loop that is finishing, or ends without a
    /// connection (cancelled, superseded), is not joined: the caller connects as before, which is
    /// also what keeps an explicit "connect" working after the user cancels a reconnect.
    /// </summary>
    /// <returns>The loop's connection, or null when there is no loop to join.</returns>
    private async Task<TConn?> TryJoinReconnectAsync(string key, TConfig config, CancellationToken ct)
    {
        TaskCompletionSource<Exception?>? joined = null;
        TaskCompletionSource<Exception?>? handedTo = null;
        while (true)
        {
            TaskCompletionSource<Exception?>? next;
            if (handedTo is not null)
            {
                // The loop this caller waited on was replaced, and handed its waiters to its successor's first attempt.
                // Waited on whatever the registry says now: by the time this caller looks, the successor may already
                // have ended ("Stop trying"), and finding no loop it connected by itself, out of reach of the cancel.
                next = handedTo;
                handedTo = null;
            }
            else
            {
                if (!ReconnectTasks.TryGetValue(key, out var loop) || loop.IsCompleted) return null;
                if (_finishingReconnects.ContainsKey(key)) return null;
                if (!_nextAttempt.TryGetValue(key, out next) || ReferenceEquals(next, joined)) return null;
            }
            joined = next;

            Console.Error.WriteLine($"[{LogPrefix}] Connect for {key} joins the running reconnect loop");
            // Somebody wants the host now: the attempt runs without waiting out the backoff. It is
            // still one of the loop's attempts and counts toward its ceiling, which is why a loop is
            // woken ONCE (the loop removes its waker after using it): callers arriving every few
            // seconds against a host that stays down would otherwise spend all thirty attempts in a
            // minute and report the host failed long before the backoff would have.
            if (_backoffWake.TryRemove(key, out var wake)) wake.TrySetResult();
            var failure = await next.Task.WaitAsync(ct).ConfigureAwait(false);
            JoinerWokeForTests?.Invoke(key);

            if (Connections.TryGetValue(key, out var connection) && IsUsable(connection))
            {
                ThrowIfReuseConflicts(connection, config);
                return connection;
            }
            // A classified failure is the answer this caller would have got from a connect of its own, and it is the one
            // that says what is wrong ("WSL isn't responding", "connection refused"); wrapped, it reached the user as
            // "The request failed on the backend (IOException)".
            if (failure is ConnectionFailedException classified)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(classified);
            if (failure is not null)
                throw new IOException($"The connection to {key} is reconnecting; its latest attempt failed", failure);
            // The loop ended without a verdict. When "Reconnect now" replaced it, its successor is joined the same way:
            // a connect of this caller's own would run beside it, out of reach of "Stop trying".
            if (_handedOver.TryGetValue(next, out var successor)) handedTo = successor;
        }
    }

    private async Task<TConn> ConnectUnderLockAsync(string key, TConfig config,
        CancellationTokenSource inProgressCts, CancellationToken ct, IProgress<ConnectionProgress>? progress)
    {
        var connectLock = GetConnectLock(key);
        await connectLock.WaitAsync(inProgressCts.Token).ConfigureAwait(false);

        try
        {
            // Queued behind the lock while the user disconnected: the hold applies to it too.
            ThrowIfDetachedByUser(key);

            TConn? existing;
            // Double-check after acquiring the lock.
            if (Connections.TryGetValue(key, out existing) && IsUsable(existing))
            {
                ThrowIfReuseConflicts(existing, config);
                _installAllowed.TryRemove(key, out _);
                return existing;
            }

            // Everything below is slow: disposing a stale connection joins its read loops (seconds),
            // then the bootstrap starts processes. A free lock is taken synchronously, so without
            // this it all ran on the CALLER's thread — for a message handler, the GUI's WebSocket
            // read thread, which then read no other message (heartbeats included) until it was done:
            // the first command after a reconnect timed out with "no reply and no progress".
            await Task.Yield();

            // Remove stale connection if any — by VALUE, and unsubscribed before disposal, exactly
            // as RemoveConnection does. Disposing it while still subscribed let its own dying
            // Disconnected run the eviction/reconnect handler for a connection this path is
            // already replacing.
            if (existing is not null)
            {
                ((ICollection<KeyValuePair<string, TConn>>)Connections)
                    .Remove(new KeyValuePair<string, TConn>(key, existing));
                existing.Disconnected -= OnConnectionDisconnected;
                existing.Dispose();
            }

            var connection = NewConnection(key, config, PolicyFor(key));
            ApplyReplaceApproval(key, connection);
            var published = false;

            // Times each named bootstrap stage, using the same op names on both transports so
            // SSH and WSL connects stay directly comparable.
            var timedProgress = PerfStageTimer.Wrap(WrapConnectProgress(key, progress), key);

            // The connect budget counts MACHINE time only. The connection is handed the deadline
            // so a step that waits on a person (the replace-running-server confirmation) can stop
            // its clock for the duration — see RemoteConnectionBase.ConfirmDeploymentAsync.
            using var connectDeadline = new ConnectDeadline(ConnectTimeout);
            connection.ConnectDeadline = connectDeadline;
            _activeDeadlines[key] = connectDeadline;

            try
            {
                await ConnectionTimeout.RunWithDeadlineAsync(
                    connectionKey: key,
                    deadline: connectDeadline,
                    bootstrap: c => BootstrapAsync(connection, c, timedProgress),
                    onState: OnBootstrapStateChanged,
                    ct: inProgressCts.Token).ConfigureAwait(false);

                switch (PublishEstablished(key, connection, inProgressCts.Token))
                {
                    case PublishOutcome.Published:
                        published = true;
                        lock (_sayGate) // a Disconnect at its last step either sees this connection or has left its mark
                            if (_saidOverConnect.TryRemove(key, out _)) SayConnectedIfSo(key);
                        OnConnectionEstablished(key, config, connection);
                        RaiseBridgeConnected(config, connection);
                        ReportOlderServer(key, connection); // after Connected: the tab shows it until the next state
                        ReportEarlyBuild(key, connection);
                        _installAllowed.TryRemove(key, out _); // it is there: the next question is about another install
                        return connection;

                    case PublishOutcome.Cancelled:
                        // The bootstrap won its race with a cancel (CancelConnect, a Disconnect) by
                        // an instant, so the wrapper above has already said Connected. Say what a
                        // cancel one instant earlier would have said, and hand out nothing.
                        OnBootstrapStateChanged(new ConnectionStateChangedEventArgs(
                            key, ConnectionStateKind.Failed,
                            error: "Connection cancelled",
                            failureReason: ConnectionFailureReason.Cancelled));
                        throw new OperationCanceledException(inProgressCts.Token);

                    case PublishOutcome.Dropped:
                        // The bridge dropped between the bootstrap and the publish. Its Disconnected
                        // found no registry entry, so nothing reconnects it unless this does — the
                        // same eviction → reconnect a drop one instant later would have run.
                        if (!IsDisposed)
                        {
                            OnBeforeReconnect(key, connection);
                            StartReconnect(key, config);
                        }
                        throw new IOException($"The connection to {key} dropped as it was established");

                    default: // DroppedElsewhere: its own Disconnected evicted it and started the reconnect
                        throw new IOException($"The connection to {key} dropped as it was established");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !inProgressCts.IsCancellationRequested)
            {
                // Skip when the caller cancelled — no point diagnosing an intentional abort.
                WatchSetup(key, ex);
                OnBootstrapFailed(key, config, ex);
                throw;
            }
            finally
            {
                // Closes the final stage and records connect.total, for successes and failures
                // alike — a slow failure is as interesting as a slow success.
                PerfStageTimer.DisposeIfTimer(timedProgress);
                ((ICollection<KeyValuePair<string, ConnectDeadline>>)_activeDeadlines)
                    .Remove(new KeyValuePair<string, ConnectDeadline>(key, connectDeadline));
                connection.ConnectDeadline = null;

                // A failed (or cancelled) bootstrap never reached the registry, so nothing else
                // can release it: unsubscribe and dispose, as RunReconnectAttemptAsync does. Left
                // alone it kept its half-built transport (an SshClient, a wsl.exe process) and a
                // live Disconnected subscription into this manager.
                if (!published)
                {
                    connection.Disconnected -= OnConnectionDisconnected;
                    connection.Dispose();
                }
            }
        }
        finally
        {
            connectLock.Release();
        }
    }

    /// <summary>
    /// Runs one RECONNECT attempt against a freshly built connection under this manager's connect
    /// budget, and guarantees that a connection which never reached the registry is unsubscribed
    /// and disposed.
    ///
    /// <para>Both halves are load-bearing. Without the budget an attempt is bounded only by the
    /// SUM of its stage timeouts, which on WSL is ~3.5 minutes with no <c>Failed(Timeout)</c> to
    /// show for it; the deadline is handed to the connection (not just used as a token) so a step
    /// that waits on a PERSON can suspend it. Without the disposal, a retry ramp against a host
    /// that stays down leaks one half-built connection — and one live <c>Disconnected</c>
    /// subscription — per attempt.</para>
    ///
    /// <para><paramref name="attempt"/> returns the connection it PUBLISHED, which may be a
    /// different one another caller won the race with; anything other than the connection built
    /// here is treated as "this one was not published" and released.</para>
    /// </summary>
    protected async Task<TConn?> RunReconnectAttemptAsync(
        string key, TConfig config,
        Func<TConn, ConnectDeadline, CancellationToken, Task<TConn?>> attempt,
        CancellationToken ct, RemoteConnectPolicy? policy = null)
    {
        var connection = NewConnection(key, config, policy ?? ConnectPolicy);
        // An approval is for the connect the user asked for, never for an unattended probe.
        if (connection.ConnectPolicy == RemoteConnectPolicy.Full) ApplyReplaceApproval(key, connection);
        TConn? published = null;

        using var deadline = new ConnectDeadline(ConnectTimeout);
        connection.ConnectDeadline = deadline;
        _activeDeadlines[key] = deadline;

        try
        {
            published = await attempt(connection, deadline, ct).ConfigureAwait(false);
            return published;
        }
        finally
        {
            // The deadline dies with this attempt; a published connection must not keep
            // pointing at it.
            ((ICollection<KeyValuePair<string, ConnectDeadline>>)_activeDeadlines)
                .Remove(new KeyValuePair<string, ConnectDeadline>(key, deadline));
            connection.ConnectDeadline = null;

            if (!ReferenceEquals(published, connection))
            {
                connection.Disconnected -= OnConnectionDisconnected;
                connection.Dispose();
            }
        }
    }

    private enum PublishOutcome
    {
        /// <summary>In the registry, usable, and nobody cancelled: hand it out.</summary>
        Published,
        /// <summary>The connect was cancelled; nothing is left published.</summary>
        Cancelled,
        /// <summary>Dropped before it was published; this call evicted it, and nothing else has reacted.</summary>
        Dropped,
        /// <summary>Dropped after it was published; its own Disconnected evicted it and reacted.</summary>
        DroppedElsewhere,
    }

    /// <summary>
    /// The one publish step for a connection a bootstrap — initial or reconnect — just established.
    ///
    /// <para>
    /// A bridge can drop in the window between the bootstrap completing and the registry write,
    /// and its <c>Disconnected</c> runs <see cref="OnConnectionDisconnected"/> at once: that finds
    /// no entry for the connection, disposes it, and starts no reconnect. The dead connection was
    /// then published anyway — reported Connected, handed to the caller, and never reconnected.
    /// Likewise a cancel (<see cref="CancelConnect"/>, a deliberate disconnect, which cancels and
    /// then removes) that lands just before the write was outrun by it and the connection
    /// reappeared on a host the user had just left. So the checks run AFTER the write as well as
    /// before it: a drop or a cancel on either side of the write is seen by one of them, and the
    /// entry is withdrawn by VALUE, which also says who reacted to the drop.
    /// </para>
    /// </summary>
    private PublishOutcome PublishEstablished(string key, TConn connection, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return PublishOutcome.Cancelled;

        Connections[key] = connection;

        if (!ct.IsCancellationRequested && IsUsable(connection)) return PublishOutcome.Published;

        var evicted = ((ICollection<KeyValuePair<string, TConn>>)Connections)
            .Remove(new KeyValuePair<string, TConn>(key, connection));
        if (ct.IsCancellationRequested) return PublishOutcome.Cancelled;
        return evicted ? PublishOutcome.Dropped : PublishOutcome.DroppedElsewhere;
    }

    /// <summary>
    /// Cancels every initial connect in flight for the given connection key — the one
    /// bootstrapping (Failed(Cancelled) via RunWithDeadlineAsync's cancellation path) and any
    /// queued behind it on the connect lock (they end without ever starting).
    /// Returns true if any was in flight and was cancelled.
    /// </summary>
    public bool CancelConnect(string connectionKey)
    {
        if (string.IsNullOrEmpty(connectionKey)) return false;
        if (!_inProgressCts.TryGetValue(connectionKey, out var connects)) return false;

        var cancelled = false;
        foreach (var cts in connects.Keys)
        {
            try
            {
                cts.Cancel();
                cancelled = true;
            }
            catch (ObjectDisposedException) { /* raced with that connect's exit */ }
        }
        return cancelled;
    }

    /// <summary>Removes, unsubscribes, and disposes the connection for <paramref name="key"/>.</summary>
    /// <param name="beforeDispose">Runs after eviction, before disposal (tracing hook).</param>
    protected bool RemoveConnection(string key, Action? beforeDispose = null)
    {
        if (!Connections.TryRemove(key, out var connection)) return false;

        beforeDispose?.Invoke();
        connection.Disconnected -= OnConnectionDisconnected;
        connection.Dispose();
        return true;
    }

    /// <summary>Removes and disposes the connection for the given config, if one exists.</summary>
    public virtual void Remove(TConfig config) => RemoveConnection(BuildKey(config));

    // --- ISessionBridgeManager ----------------------------------------------

    public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
        CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
    {
        if (config is not TConfig typed)
            throw new ArgumentException(
                $"Expected {typeof(TConfig).Name}, got {config.GetType().Name}");

        return await GetOrCreateAsync(typed, ct, progress).ConfigureAwait(false);
    }

    public void RemoveBridge(TransportConfig config)
    {
        if (config is TConfig typed) Remove(typed);
    }

    /// <summary>
    /// The deliberate restart: the live connection is ended FOR a successor and the successor is
    /// announced as a reconnect. Declared here, on the class that lists
    /// <see cref="ISessionBridgeManager"/>, so it is the implementation for every remote manager
    /// (a member declared on a derived class would not be).
    /// <list type="bullet">
    ///   <item>A reconnect loop running for the key is superseded: this call owns the outcome.</item>
    ///   <item>The old connection is evicted with the manager's own handler detached first — for
    ///     the manager this is not a drop — and then raises <c>Disconnected</c> to everyone else
    ///     attached (<see cref="RemoteConnectionBase.EndForReplacement"/>) before it is disposed.</item>
    ///   <item>The successor comes up through the ordinary connect, and is then announced exactly
    ///     as a reconnect's success is: transport extra, then <see cref="BridgeReconnected"/>.</item>
    ///   <item>If it does not come up, the key is handed to the reconnect loop: what was attached
    ///     to the old connection is waiting for a terminal answer, and the loop is what gives one
    ///     (reconnected, or failed / cancelled by the user). The caller still sees the failure.</item>
    /// </list>
    /// </summary>
    public virtual async Task<ISessionBridge> ReplaceBridgeAsync(TransportConfig config,
        CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
    {
        if (config is not TConfig typed)
            throw new ArgumentException(
                $"Expected {typeof(TConfig).Name}, got {config.GetType().Name}");
        if (IsDisposed) throw new ObjectDisposedException(GetType().Name);

        if (ConnectPolicy == RemoteConnectPolicy.AttachOnly)
            throw new InvalidOperationException("An attach-only connection manager does not replace connections");

        var key = BuildKey(typed);
        var owed = CancelReconnectLoop(key, LoopCancel.Superseded);

        if (Connections.TryRemove(key, out var replaced))
        {
            replaced.Disconnected -= OnConnectionDisconnected;
            replaced.EndForReplacement($"The connection to {key} was replaced by a fresh one");
            replaced.Dispose();
            owed = true;
        }

        try
        {
            var connection = await GetOrCreateAsync(typed, ct, progress).ConfigureAwait(false);
            if (owed)
            {
                OnReconnected(key, connection);
                Flows.Continue(key);
                BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs(key, connection));
            }
            return connection;
        }
        catch (Exception) when (owed && !IsDisposed)
        {
            Console.Error.WriteLine(
                $"[{LogPrefix}] Replacement connection for {key} did not come up; reconnecting");
            StartReconnect(key, typed);
            throw;
        }
    }

    public bool CanReportConnectedBridge => true;

    /// <summary>
    /// The registered connection for <paramref name="config"/> when it is usable; null otherwise.
    /// Never bootstraps — see <see cref="ISessionBridgeManager.TryGetConnectedBridge"/>.
    /// </summary>
    public ISessionBridge? TryGetConnectedBridge(TransportConfig config)
        => config is TConfig typed
           && Connections.TryGetValue(BuildKey(typed), out var existing)
           && IsUsable(existing)
            ? existing
            : null;

    /// <summary>
    /// True while the bootstrap running for <paramref name="config"/>'s key has its connect
    /// deadline suspended — which the connections do exactly while a person is being asked
    /// (credential prompt, replace-server confirmation).
    /// </summary>
    public bool IsAwaitingUser(TransportConfig config)
        => config is TConfig typed
           && _activeDeadlines.TryGetValue(BuildKey(typed), out var deadline)
           && deadline.IsSuspended;

    // --- Disconnect → reconnect ---------------------------------------------

    /// <summary>
    /// Evicts a dropped connection and starts its reconnect loop. Shared handler for every
    /// connection this manager owns; the paired <c>-=</c> lives here and in
    /// <see cref="RemoveConnection"/> / <see cref="Dispose"/>.
    /// </summary>
    protected void OnConnectionDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        if (sender is not TConn connection) return;

        // Find and remove the disconnected connection by reference.
        string? disconnectedKey = null;
        foreach (var (key, existing) in Connections)
        {
            if (ReferenceEquals(existing, connection))
            {
                connection.Disconnected -= OnConnectionDisconnected;
                // By VALUE, as where a connection is replaced: one published under this key since the look above is
                // live, and removing it by key evicted it and started a reconnect beside it.
                if (((ICollection<KeyValuePair<string, TConn>>)Connections).Remove(new KeyValuePair<string, TConn>(key, existing)))
                    disconnectedKey = key;
                break;
            }
        }

        if (disconnectedKey is not null) _lastSeen[disconnectedKey] = BackoffTime.GetUtcNow();
        OnConnectionDropped(disconnectedKey, connection);

        if (disconnectedKey is null || IsDisposed) return;

        OnBeforeReconnect(disconnectedKey, connection);
        StartReconnect(disconnectedKey, GetConfig(connection));
    }

    // Keys whose reconnect loop has SUCCEEDED and is raising its success events, but whose task
    // is still in ReconnectTasks because its finally has not run yet. A drop during those
    // handlers — the new bridge dies while BridgeReconnected subscribers are re-attaching — used
    // to find that finishing task, conclude a loop was already running, and start none: a lost
    // wakeup, and that key never reconnected again. StartReconnect treats a finishing loop as
    // absent. The value is the finishing loop's own CTS, so a loop removes ITS mark only: by key,
    // a loop's exit removed the mark of the successor that replaced it, and a drop during the
    // successor's success handlers found it "live" and deferred to it — the same lost wakeup.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _finishingReconnects = new();

    /// <summary>Removes this loop's finishing mark, never a successor's. True when it was still there.</summary>
    private bool TakeFinishingMark(string key, CancellationTokenSource loop)
        => ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_finishingReconnects)
            .Remove(new KeyValuePair<string, CancellationTokenSource>(key, loop));

    /// <summary>
    /// The outcome of each live reconnect loop's NEXT attempt, per key: null when it published a
    /// connection (or the loop ended without one), the attempt's failure otherwise. A connect that
    /// arrives while a loop is running joins this instead of bootstrapping the host beside it —
    /// see <see cref="TryJoinReconnectAsync"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Exception?>> _nextAttempt = new();

    /// <summary>
    /// A superseded loop's CTS → its successor's first attempt, recorded by <see cref="StartReconnect"/> under the gate
    /// and taken by the superseded loop as it ends, which hands its own last attempt to it (<see cref="_handedOver"/>).
    /// </summary>
    private readonly ConcurrentDictionary<CancellationTokenSource, TaskCompletionSource<Exception?>> _successorOf = new();

    /// <summary>
    /// A replaced loop's last attempt → the successor attempt its waiters follow (<see cref="TryJoinReconnectAsync"/>).
    /// Recorded before that attempt is settled, so a waiter that wakes finds it however late it runs. Weak: it lives
    /// as long as somebody holds the attempt.
    /// </summary>
    private readonly ConditionalWeakTable<TaskCompletionSource<Exception?>, TaskCompletionSource<Exception?>> _handedOver = new();

    /// <summary>
    /// Takes an ending loop out of reach: from here a drop starts a loop of its own instead of deferring to this one (its
    /// finishing mark used to go first, and a drop between that and the task's removal started nothing), and a supersede
    /// finds nothing to replace. Takes the hand-over one recorded for it, in one step under
    /// the gate <see cref="StartReconnect"/> records under. A supersede then either landed first, and its hand-over is
    /// taken here, or finds no CTS to replace and records nothing. They were two steps: the take, then the CTS's removal
    /// in <see cref="OnReconnectLoopEnded"/>, and a "Reconnect now" landing between them recorded a hand-over nothing
    /// would ever take, kept until the manager was disposed.
    /// </summary>
    private TaskCompletionSource<Exception?>? RetireLoop(string key, CancellationTokenSource cts)
    {
        lock (_reconnectGate)
        {
            TakeFinishingMark(key, cts);
            ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_speaker)
                .Remove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
            ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_reconnectCts)
                .Remove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
            return _successorOf.TryRemove(cts, out var successor) ? successor : null;
        }
    }

    /// <summary>Hand-overs recorded for replaced loops and not yet taken by them. Zero once every loop has ended.</summary>
    internal int HandOversPendingForTests => _successorOf.Count;

    /// <summary>Called by a connect that waited on a reconnect attempt, as it wakes and before it looks again. Tests park it here.</summary>
    internal Action<string>? JoinerWokeForTests { get; set; }

    /// <summary>Wakes a live loop's backoff so the attempt a joiner waits on runs now.</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _backoffWake = new();

    /// <summary>
    /// Starts a reconnect loop for the key unless one is already running — or, with
    /// <paramref name="supersede"/>, in place of the one that is ("Reconnect now"). The ONE way a
    /// reconnect loop comes to exist: SSH's manual restart used to call <see cref="ReconnectAsync"/>
    /// itself and write both registries by key, so a loop a drop had just started could survive
    /// beside it with the key's CTS slot pointing at only one of the two — the other ran its 30
    /// attempts with nothing able to cancel it.
    /// </summary>
    /// <remarks>
    /// The loop is built lazily and published before it is released; its CTS is created and
    /// registered in the same gated step that publishes the task, so a cancel can reach every loop
    /// the moment it is visible. <see cref="CreateReconnectCts"/> still runs only for a loop that
    /// is actually published, never for a redundant one that defers to a live loop. A task that has
    /// completed, or is in its success handlers (<see cref="_finishingReconnects"/>), is replaced
    /// rather than deferred to. A superseded loop is cancelled as <see cref="LoopCancel.Superseded"/>
    /// and ends silently: its successor owns the key's outcome.
    /// </remarks>
    /// <param name="onlyIfAway">Only in place of a loop that is probing an away host; otherwise nothing is started.</param>
    /// <returns>True when a new loop was started.</returns>
    protected bool StartReconnect(string key, TConfig config, bool supersede = false, bool onlyIfAway = false)
    {
        // The registry holds this stand-in for the loop, completed when the loop has ended and
        // removed its own entry. The loop itself is started only once it is published and
        // cancellable, by a direct call outside the gate — so it runs on this thread up to its
        // first await (the backoff delay) whatever the caller's synchronization context, and its
        // first Reconnecting is raised before StartReconnect returns, the order SSH's manual
        // restart always had.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var self = done.Task;

        CancellationTokenSource? superseded = null;
        CancellationTokenSource? cts = null;
        var first = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = false;
        lock (_sayGate)
        lock (_reconnectGate)
        {
            // Asked under the gate every cancel takes: a loop the user has just stopped is not started over.
            if (onlyIfAway && !IsAway(key)) return false;

            // The user disconnected the host while whoever calls this was on the way here (a link that dropped at that
            // instant, a replacement). Disconnect holds the key before it cancels under this gate, so it is seen here
            // or finds the loop.
            if (_userDetached.ContainsKey(key))
            {
                left = true;
                // A loop the disconnect took, or is about to take, tells the waiters itself. One that was replaced, or
                // has ended, says nothing more.
                if (ReconnectTasks.TryGetValue(key, out var running) && !running.IsCompleted
                    && !_finishingReconnects.ContainsKey(key)
                    && (_speaker.ContainsKey(key)
                        || (_loopOf.TryGetValue(running, out var loop) && IsReconnectAbandoned(key, loop)))) return false;
            }

            while (!left)
            {
                if (ReconnectTasks.TryAdd(key, self))
                {
                    // Whatever loop still speaks for the key is replaced: one that runs, one told to stop, or one
                    // that is reporting a connection which has dropped again.
                    if (_speaker.TryRemove(key, out var previous))
                    {
                        _cancelVerdicts[previous] = LoopCancel.Superseded;
                        if (supersede)
                        {
                            _reconnectCts.TryRemove(key, out _);
                            superseded = previous;
                        }
                    }

                    try
                    {
                        cts = CreateReconnectCts(key);
                        _loopOf[self] = cts;
                        // Joinable from the moment it is published: whoever waited on the loop it replaces comes here.
                        _nextAttempt[key] = first;
                        if (superseded is not null) _successorOf[superseded] = first;
                    }
                    catch (ObjectDisposedException)
                    {
                        // The manager was disposed under us: nothing may start.
                        ((ICollection<KeyValuePair<string, Task>>)ReconnectTasks)
                            .Remove(new KeyValuePair<string, Task>(key, self));
                    }
                    break;
                }

                // TryRemove, not ContainsKey: taking the finishing mark is how a finishing loop
                // learns it was replaced (see ReconnectAsync's re-check), so exactly one side
                // carries on. A supersede takes it too, for the same reason.
                if (ReconnectTasks.TryGetValue(key, out var existing)
                    && !existing.IsCompleted
                    && !_finishingReconnects.TryRemove(key, out _)
                    && _speaker.ContainsKey(key)
                    && !supersede)
                {
                    break; // a live loop owns this key; one that was taken from it, or has retired, does not
                }

                if (existing is not null)
                    ((ICollection<KeyValuePair<string, Task>>)ReconnectTasks)
                        .Remove(new KeyValuePair<string, Task>(key, existing));
            }
        }

        if (left)
        {
            Console.Error.WriteLine($"[{LogPrefix}] Not reconnecting {key}: the user disconnected it");
            BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, new ReconnectAbandonedException(key)));
            return false;
        }

        if (superseded is not null)
        {
            try { superseded.Cancel(); }
            catch (ObjectDisposedException) { /* that loop ended in the meantime */ }
        }

        if (cts is null)
        {
            done.TrySetResult();
            return false;
        }

        _ = RunLoopAsync(cts);
        return true;

        async Task RunLoopAsync(CancellationTokenSource loopCts)
        {
            try
            {
                await ReconnectAsync(key, config, loopCts, first).ConfigureAwait(false);
            }
            finally
            {
                // Remove THIS entry only. A loop started after this one was marked finishing
                // owns the key now, and a by-key removal would evict it.
                lock (_reconnectGate)
                {
                    ((ICollection<KeyValuePair<string, Task>>)ReconnectTasks)
                        .Remove(new KeyValuePair<string, Task>(key, self));
                    _loopOf.TryRemove(self, out _);
                    _cancelVerdicts.TryRemove(loopCts, out _); // kept until now: a disconnect asks why this loop ended
                }
                done.TrySetResult();
            }
        }
    }

    /// <summary>
    /// The reconnect loop. Owns the backoff schedule, the attempt ceiling, the cancellation
    /// checks, and — critically — the event ordering on both exits, so neither transport can
    /// drift: success is always Connected → transport extra → BridgeReconnected, and giving up
    /// is always Failed → transport extra → BridgeReconnectFailed. The ramp running out is not giving up
    /// while the host is needed: the loop goes on probing it as away, silently for whoever waits on it, and
    /// only a failure that needs a person (<see cref="AwayHostPolicy.NeedsUser"/>) or a cancel ends it. A loop that was superseded
    /// (<see cref="IsReconnectSuperseded"/>) or cut short by disposal raises neither; one ended by
    /// a deliberate disconnect (<see cref="IsReconnectAbandoned"/>) raises BridgeReconnectFailed
    /// alone, to release its waiters without reporting a failure nobody had.
    /// </summary>
    /// <param name="first">The first attempt's outcome, when it was registered with the loop (<see cref="StartReconnect"/>).</param>
    protected async Task ReconnectAsync(string key, TConfig config, CancellationTokenSource cts,
        TaskCompletionSource<Exception?>? first = null)
    {
        var ct = cts.Token;
        Exception lastException = new IOException(ReconnectFailedMessage);
        var next = first;
        var wokenOnce = false;
        TaskCompletionSource? armedWake = null;
        // Settles the attempt joiners are waiting on (TryJoinReconnectAsync). Null: look at the
        // registry (a published connection, or none because the loop ended).
        void SettleAttempt(Exception? failure) => next?.TrySetResult(failure);

        // Whether the loop ended because somebody took the key from it, which is not a failure.
        bool EndedForAnother()
        {
            // A loop that a newer one replaced (SSH's "Reconnect now"), or whose manager is being disposed, has NOT
            // given up on the host: raising Failed for it told every terminal on that host its link was gone for good
            // while the successor loop went on to reconnect it.
            if (IsDisposed || IsReconnectSuperseded(key, cts))
            {
                Console.Error.WriteLine(
                    $"[{LogPrefix}] Reconnect loop for {key} ended without a verdict " +
                    (IsDisposed ? "(manager disposed)" : "(superseded by a newer reconnect)"));
                return true;
            }

            // The user disconnected the host while this loop was running. Terminal for the waiters, so they are
            // released, but it is not a failure: no Failed state, no transport extra. Disconnected, raised by the
            // disconnect itself, is the visible outcome; a Failed beside it told the user a reconnect had failed that
            // they had just cancelled by asking to leave.
            if (!IsReconnectAbandoned(key, cts)) return false;
            Console.Error.WriteLine(
                $"[{LogPrefix}] Reconnect loop for {key} abandoned (host disconnected by the user)");
            BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, new ReconnectAbandonedException(key)));
            return true;
        }

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (ct.IsCancellationRequested) break;

                var awayProbe = attempt - MaxReconnectAttempts; // from 1; not positive during the ramp
                var away = awayProbe > 0;
                if (away)
                {
                    if (HostNeeded is null) break;
                    if (!HostNeeded(key)) { if (ReleaseUnneeded(key, ct)) return; break; }
                    if (awayProbe == 1)
                        Console.Error.WriteLine($"[{LogPrefix}] {key} is away; probing it until it is back");
                    _away[key] = cts;
                }

                if (attempt > 1 || next is null)
                {
                    SettleAttempt(null);
                    var last = next;
                    next = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    // Never over a successor's: whoever joined that one would find nothing to wait on when this loop
                    // ends, and connect by itself, out of reach of "Stop trying".
                    lock (_reconnectGate)
                        if (_speaker.TryGetValue(key, out var speaking) && ReferenceEquals(speaking, cts)) _nextAttempt[key] = next;
                        else if (last is not null)
                            ((ICollection<KeyValuePair<string, TaskCompletionSource<Exception?>>>)_nextAttempt)
                                .Remove(new KeyValuePair<string, TaskCompletionSource<Exception?>>(key, last)); // settled: nobody's next
                }

                OnReconnectAttemptStarting(key, attempt);

                // Replaced or left since the look above: nothing is said, and the wait below ends at once.
                Say(key, ct, away
                    ? AwayState(key, lastException)
                    : new ConnectionStateChangedEventArgs(
                        key, ConnectionStateKind.Reconnecting,
                        attempt: attempt, maxAttempts: MaxReconnectAttempts));

                // One wake per ramp (TryJoinReconnectAsync): armed until a joiner uses it. Away probes are
                // not counted, so each can be woken.
                var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!wokenOnce || away) _backoffWake[key] = armedWake = wake;
                if (away)
                {
                    await WaitForAwayProbeAsync(awayProbe, wake.Task, ct).ConfigureAwait(false);
                }
                else
                {
                    var delayMs = BackoffDelayMs(attempt);
                    Console.Error.WriteLine(
                        $"[{LogPrefix}] Reconnect attempt {attempt} for {key} in {delayMs}ms");
                    await DelayUnlessAsync(TimeSpan.FromMilliseconds(delayMs), wake.Task, ct).ConfigureAwait(false);
                }
                ((ICollection<KeyValuePair<string, TaskCompletionSource>>)_backoffWake)
                    .Remove(new KeyValuePair<string, TaskCompletionSource>(key, wake));
                if (wake.Task.IsCompleted) wokenOnce = true;
                if (wake.Task.IsCompleted && !ct.IsCancellationRequested)
                    Console.Error.WriteLine($"[{LogPrefix}] Reconnect attempt {attempt} for {key} woken by a waiting connect");

                if (ct.IsCancellationRequested) break;

                TConn? reconnected;
                try
                {
                    reconnected = await TryReconnectAttemptAsync(key, config, attempt, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    var recorded = ClassifyAttemptFailure(key, attempt, ex);
                    SettleAttempt(recorded ?? ex);
                    if (recorded is null && !away) break;
                    lastException = recorded ?? ex;
                    // Trying again changes nothing until a person acts: stop, and say what is wrong.
                    if (recorded is ConnectionFailedException classified && AwayHostPolicy.NeedsUser(classified.Reason))
                    {
                        WatchSetup(key, recorded);
                        break;
                    }
                    continue;
                }

                if (reconnected is null)
                {
                    SettleAttempt(new IOException($"Reconnect attempt {attempt} for {key} did not connect"));
                    continue;
                }

                Console.Error.WriteLine(
                    $"[{LogPrefix}] Reconnected to {key} on attempt {attempt}");

                // From here this loop only raises events. A drop inside those handlers must be
                // able to start a NEW loop rather than finding this one and deferring to it.
                _finishingReconnects[key] = cts;

                // A drop between the publish and the line above found this loop live and deferred
                // to it — so it must not now report Connected and exit. Who carries on is settled
                // by the finishing mark: still ours means nothing replaced this loop, and it tries
                // again; gone means a drop after it was set started a successor, which owns the key.
                if (!IsUsable(reconnected))
                {
                    if (TakeFinishingMark(key, cts)) continue;
                    return;
                }

                // A cancel that landed after the attempt's own post-publish check — a Disconnect
                // (cancel, then evict), a "Reconnect now" that replaced this loop, disposal — must
                // not be followed by Connected: that reported a host the user had just left as
                // connected again, AFTER its Disconnected. The verdict decides what the exit says,
                // exactly as for a cancel during the backoff. Only a plain "cancel reconnect" that
                // lost the race to a successful attempt still reports the success: the connection
                // is published and live, and Failed would be the false statement.
                if (ct.IsCancellationRequested
                    && (IsDisposed || IsReconnectSuperseded(key, cts) || IsReconnectAbandoned(key, cts)))
                {
                    TakeFinishingMark(key, cts);
                    break;
                }

                // Joiners take the published connection now, beside the Connected below.
                SettleAttempt(null);
                bool said;
                lock (_sayGate)
                {
                    said = Say(key, ct, new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Connected));
                    // Only a subscriber that disconnects while it hears Connected gets here: its Disconnected came
                    // first for the others, and Connected must not be the last word on a host the user left.
                    if (said && IsReconnectAbandoned(key, cts))
                        RaiseConnectionStateChanged(new ConnectionStateChangedEventArgs(
                            key, ConnectionStateKind.Disconnected));
                }
                if (!said || IsReconnectAbandoned(key, cts))
                {
                    TakeFinishingMark(key, cts);
                    break;
                }
                ReportOlderServer(key, reconnected);
                ReportEarlyBuild(key, reconnected);
                _installAllowed.TryRemove(key, out _);
                RaiseBridgeConnected(config, reconnected);
                OnReconnected(key, reconnected);
                // A host that was being replaced is back on its new server: the flow continues (a no-op otherwise).
                Flows.Continue(key);
                BridgeReconnected?.Invoke(this,
                    new SessionBridgeReconnectedEventArgs(key, reconnected));
                return;
            }

            if (EndedForAnother()) return;

            // Stopped at a failure only a person can fix, out of attempts with nobody having said the
            // host is needed, or cancelled with nothing taking over (a user's
            // "cancel reconnect") — terminal either way, so consumers waiting on this key's
            // reconnect are told rather than left waiting. Fire Failed.
            Console.Error.WriteLine(
                $"[{LogPrefix}] Reconnect ended for {key} " +
                $"(cancelled={ct.IsCancellationRequested}) — giving up");

            // Whoever joined this loop is told it failed. Told nothing, it took the host for free and connected by
            // itself, so "Stop trying" was followed by a full connect.
            SettleAttempt(lastException);

            // Forwarded to the frontend by EventBridge: same allowlist as a reply, so the raw
            // transport text (attach command lines, paths) stays in the log.
            if (!Say(key, ct, new ConnectionStateChangedEventArgs(
                key, ConnectionStateKind.Failed, error: App.ErrorSanitizer.ForClient(lastException),
                failureReason: (lastException as ConnectionFailedException)?.Reason,
                setup: (lastException as ConnectionFailedException)?.Setup)))
            {
                EndedForAnother(); // replaced or left since it was asked above
                return;
            }
            OnReconnectFailed(key, lastException);
            if (Flows.PhaseOf(key) == ReplaceFlowPhase.Replace) Flows.Fail(key, "The host could not be reconnected after the update.");
            BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, lastException));
        }
        finally
        {
            LeaveAway(key, cts);
            // Release anyone still waiting on an attempt this loop will never make. By value: a
            // successor loop may already have registered its own.
            // A replaced loop hands them to its successor first, so they follow it rather than look for it: it may be gone
            // by the time they wake, and they must still hear how it ended.
            if (RetireLoop(key, cts) is { } successor && next is not null && !next.Task.IsCompleted)
                _handedOver.AddOrUpdate(next, successor);
            if (next is not null)
            {
                ((ICollection<KeyValuePair<string, TaskCompletionSource<Exception?>>>)_nextAttempt)
                    .Remove(new KeyValuePair<string, TaskCompletionSource<Exception?>>(key, next));
                SettleAttempt(null);
            }
            if (armedWake is not null)
                ((ICollection<KeyValuePair<string, TaskCompletionSource>>)_backoffWake)
                    .Remove(new KeyValuePair<string, TaskCompletionSource>(key, armedWake));
            OnReconnectLoopEnded(key, cts);
        }
    }

    /// <summary>Ends an away host's loop because nothing uses the host any more: not a failure, so none is reported.</summary>
    /// <returns>False when the key is no longer this loop's to speak for.</returns>
    private bool ReleaseUnneeded(string key, CancellationToken loop)
    {
        Console.Error.WriteLine($"[{LogPrefix}] {key} is away and nothing needs it any more; no longer probing it");
        if (!Say(key, loop, new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Disconnected))) return false;
        BridgeReconnectFailed?.Invoke(this,
            new SessionBridgeReconnectFailedEventArgs(key, new ReconnectAbandonedException(key)));
        return true;
    }

    // --- Disposal -----------------------------------------------------------

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _disposeCts.Cancel();
        _setupWatch?.Dispose();
        OnDisposing();

        // Linked to the dispose token, so every loop has already been cancelled; each disposes its
        // own CTS on the way out. Only the registry is cleared here.
        _reconnectCts.Clear();
        _speaker.Clear();
        _successorOf.Clear();

        foreach (var (_, connection) in Connections)
        {
            connection.Disconnected -= OnConnectionDisconnected;
            connection.Dispose();
        }
        Connections.Clear();

        // The connect locks are dropped, not disposed: a cancelled attempt can still hold one, and
        // its finally's Release on a disposed semaphore threw ObjectDisposedException out of the
        // very cleanup that ends it. A SemaphoreSlim whose wait handle was never asked for holds
        // nothing to release.
        _connectLocks.Clear();

        _disposeCts.Dispose();
    }
}
