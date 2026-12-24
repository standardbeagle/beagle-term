using BeagleTerm.Utilities;
using BeagleTerm.PowerShell;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What an <c>sm.connect</c> would build its PowerShell host from. A spare is handed only to a
/// connect whose spec is equal, so this lists EVERY input <see cref="SessionManagerInstance.CreateHost"/>
/// takes that can differ between two sessions on one daemon:
/// <list type="bullet">
/// <item><see cref="Environment"/> — the login shell's PATH. Per daemon today, compared anyway.</item>
/// <item><see cref="DefaultPsBashRc"/> — the GUI-resolved fallback rc; a connect parameter.</item>
/// </list>
/// What is NOT here, and why it is safe: the session id and host name (a spare mints its own id
/// and the manager adopts it), the job manager (per spare, its working directory is bound on
/// adoption), the converters and services (fresh instances per host either way), the initial
/// location (the user profile for every host; <c>sm.connect</c> applies <c>requestedCwd</c> after
/// construction on both paths), and the history file (read and written per command, never at
/// construction). The connection kind and URI never reach the host.
/// <para>
/// One input is not a parameter at all: the <c>~/.psbashrc</c> on disk, which construction
/// SOURCES. A spare built before the user edited it would hand the next tab the old aliases, so
/// the pool also records the file's fingerprint (<see cref="RcFingerprint"/>) when a build begins
/// and hands the spare out only while the file still has it.
/// </para>
/// </summary>
internal sealed record SpareHostSpec(IReadOnlyDictionary<string, string>? Environment, string? DefaultPsBashRc)
{
    public bool Matches(SpareHostSpec other) =>
        DefaultPsBashRc == other.DefaultPsBashRc && SameEnvironment(Environment, other.Environment);

    private static bool SameEnvironment(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b)
    {
        if (a is null || a.Count == 0) return b is null || b.Count == 0;
        if (b is null || a.Count != b.Count) return false;
        foreach (var (key, value) in a)
            if (!b.TryGetValue(key, out var other) || other != value) return false;
        return true;
    }

    /// <summary>
    /// The rc file a host built from this spec sources (<see cref="PowerShellHost.ResolvePsBashRcPath"/>),
    /// as path + length + mtime, or path + "absent". Taken BEFORE a build starts: an edit landing
    /// during the build then reads as a mismatch at take time (the spare is discarded), never as
    /// a match for stale content.
    /// </summary>
    public string RcFingerprint()
    {
        var path = PowerShellHost.ResolvePsBashRcPath(Environment);
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : $"{path}|absent";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unknowable: unique, so it can never match and a spare is never trusted on it.
            return $"{path}|unreadable|{Guid.NewGuid():N}";
        }
    }
}

/// <summary>
/// A PowerShell host built ahead of any session, plus the job manager it was built around, under
/// a session id minted for it. Owned by the pool until a <see cref="SessionManagerInstance"/>
/// adopts it; disposed by whichever of the two holds it last.
/// </summary>
internal sealed class SpareHost : IDisposable
{
    private readonly WorkingDirectorySource _workingDirectory;

    /// <summary>
    /// What the job manager reads its working directory through. It must exist before the host,
    /// because the job manager is a host constructor argument; empty (null, as a manager's own
    /// <c>Cwd</c> is while it is being constructed) until a manager adopts the spare.
    /// </summary>
    private sealed class WorkingDirectorySource
    {
        private Func<string>? _target;
        public string Read() => Volatile.Read(ref _target)?.Invoke()!;
        public void Bind(Func<string> target) => Volatile.Write(ref _target, target);
    }

    private SpareHost(string sessionId, PowerShellHost host, BeagleJobManager jobManager,
        SessionEnvironment environment, WorkingDirectorySource workingDirectory)
    {
        _workingDirectory = workingDirectory;
        SessionId = sessionId;
        Host = host;
        JobManager = jobManager;
        Environment = environment;
    }

    public string SessionId { get; }
    public PowerShellHost Host { get; }
    public BeagleJobManager JobManager { get; }

    /// <summary>
    /// The session environment the host's Env: drive and native-command binder are bound to. Its
    /// own, never another spare's or a live session's; the adopting manager takes it over.
    /// </summary>
    public SessionEnvironment Environment { get; }

    public void BindWorkingDirectory(Func<string> cwd) => _workingDirectory.Bind(cwd);

    /// <summary>
    /// Builds one through the same arguments a session uses, serialized like one. Its completion
    /// is not warmed separately: the cost of a first Tab is process-wide and the prewarm pays it
    /// (<see cref="PowerShellHost.WarmCompletions"/>; measured, a second host's first
    /// <c>Get-Proc</c> is ~65ms with or without its own warm-up — <c>SpareHostProbe</c>).
    /// </summary>
    public static SpareHost Build(SpareHostSpec spec)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var workingDirectory = new WorkingDirectorySource();
        var environment = SessionManagerInstance.NewSessionEnvironment();
        var jobs = new BeagleJobManager(workingDirectory.Read, environment);
        try
        {
            var host = PowerShellWarmup.Serialize("spare", () =>
                SessionManagerInstance.CreateHost(sessionId, jobs, spec.Environment, spec.DefaultPsBashRc, environment));
            return new SpareHost(sessionId, host, jobs, environment, workingDirectory);
        }
        catch
        {
            try { jobs.Dispose(); } catch { }
            throw;
        }
    }

    public void Dispose()
    {
        try { Host.Dispose(); } catch (Exception ex) { RpcErrorScrub.LogFault("spare host dispose", ex); }
        try { JobManager.Dispose(); } catch (Exception ex) { RpcErrorScrub.LogFault("spare job manager dispose", ex); }
    }
}

/// <summary>The daemon's switch and factory for <see cref="SpareHostPool{TSpare}"/>.</summary>
internal static class SpareHostPool
{
    /// <summary><c>off</c>/<c>0</c>/<c>false</c>/<c>no</c> switches the spare host off.</summary>
    internal const string EnvVar = "BEAGLE_SPARE_HOST";

    /// <summary>Minutes an unclaimed spare is kept (<see cref="IdleLifetime"/>); <c>never</c> keeps it for good.</summary>
    internal const string IdleEnvVar = "BEAGLE_SPARE_HOST_IDLE_MINUTES";

    /// <summary>
    /// How long a ready spare nobody claims is kept. A spare is a whole PowerShell host held for the next tab: what makes a
    /// tab opened during a burst (a restore, a split, a few agents started together) cost milliseconds instead of a host
    /// build. Kept for good it is memory an idle machine never gets back; after this long with no tab opened it is
    /// disposed, and the next tab builds its own (a cold <c>sm.connect</c> again) and starts the next spare.
    /// </summary>
    internal static TimeSpan? IdleLifetime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TimeSpan.FromMinutes(10);
        var v = value.Trim();
        if (v.Equals("never", StringComparison.OrdinalIgnoreCase)) return null;
        return double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes) : TimeSpan.FromMinutes(10);
    }

    /// <summary>The daemon's pool, or null when <see cref="EnvVar"/> switches it off.</summary>
    public static SpareHostPool<SpareHost>? CreateForDaemon()
    {
        if (!IsEnabled(System.Environment.GetEnvironmentVariable(EnvVar)))
        {
            ServerLog.Log($"spare PowerShell host disabled ({EnvVar})", "spare");
            return null;
        }
        // A host build allocates far more than the host keeps (module analysis, script parsing,
        // JIT): once it is done, that garbage is what the daemon would otherwise sit on while idle.
        // Here rather than in the generic pool, whose tests must not run real collections.
        return new SpareHostPool<SpareHost>(spec =>
        {
            var spare = SpareHost.Build(spec);
            MemoryTrim.Schedule("spare host built");
            return spare;
        }, idleLifetime: IdleLifetime(System.Environment.GetEnvironmentVariable(IdleEnvVar)),
           onExpired: () => MemoryTrim.Schedule("spare host expired"));
    }

    internal static bool IsEnabled(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var v = value.Trim();
        return !(v.Equals("off", StringComparison.OrdinalIgnoreCase)
            || v == "0"
            || v.Equals("false", StringComparison.OrdinalIgnoreCase)
            || v.Equals("no", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Keeps at most ONE ready-built PowerShell host in the daemon, so a new tab adopts it instead
/// of building its own (~1.7s warm on Windows Debug — every <c>sm.connect</c> after the first).
/// Generic over what it holds only so its rules can be tested without building runspaces; the
/// daemon's is <c>SpareHostPool&lt;SpareHost&gt;</c>.
///
/// <para>
/// <b>When a spare is built.</b> After a connect that wanted a host has finished getting one, and
/// only when no other connect is still getting one (<see cref="BeginDemand"/>). A restore of many
/// desktops therefore builds them one after another exactly as before, and the spare starts once
/// the burst is over; a spare started mid-burst would hold the construction gate ahead of a
/// session that is already waiting. The spec is the last one a connect asked for, so the spare is
/// built for what the next tab will most likely ask.
/// </para>
/// <para>
/// <b>A connect that finds the spare still building</b> claims it and waits for it, rather than
/// building fresh. The spare already holds the construction gate (<see cref="PowerShellWarmup"/>)
/// or is first in line for it, so a fresh build would wait for the spare to finish and THEN pay
/// its own ~1.7s; waiting for the spare costs at most the remainder of a build that started
/// earlier. The claimer raises the builder to its own priority (the builder runs below normal so
/// it never competes with live work) — the same priority inheritance the gate does. Only one
/// connect can claim it; a second builds fresh. If the spare fails, or the wait exceeds the
/// caller's bound, the claimer gets nothing and builds its own.
/// </para>
/// <para>
/// <b>A spare that does not match</b> (<see cref="SpareHostSpec"/>, including an edited
/// <c>~/.psbashrc</c>) is disposed and the connect builds fresh; the next spare is built for the
/// new spec. A spare is never adapted after the fact.
/// </para>
/// <para>
/// Off with <c>BEAGLE_SPARE_HOST=off</c>. Only the real daemon has one (<c>Program</c>), never an
/// in-process test server, for the reason the prewarm is only in Program: the suite constructs
/// <see cref="SessionServer"/> constantly.
/// </para>
/// </summary>
internal sealed class SpareHostPool<TSpare> : IDisposable where TSpare : class, IDisposable
{
    private readonly Func<SpareHostSpec, TSpare> _build;
    private readonly Action<Action> _startBuild;
    private readonly object _lock = new();
    private Entry? _ready;
    private Pending? _pending;
    private int _demand;
    private SpareHostSpec? _wanted;
    private bool _disposed;
    private readonly TimeSpan? _idleLifetime;
    private readonly TimeProvider _time;
    private readonly CallbackGuard _expiryGuard = new("spare host expiry", m => ServerLog.Log(m));
    private readonly Action? _onExpired;
    private ITimer? _expiry;

    private sealed record Entry(TSpare Spare, SpareHostSpec Spec, string RcFingerprint);

    private sealed class Pending(SpareHostSpec spec)
    {
        public SpareHostSpec Spec { get; } = spec;
        public bool Claimed;
        public Thread? Builder;
        // Completed under the pool's lock, so a claimer that gives up can tell, under the same
        // lock, whether the spare was already handed to it.
        public TaskCompletionSource<Entry?> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <param name="build">Builds a spare; <see cref="SpareHost.Build"/> in the daemon.</param>
    /// <param name="startBuild">
    /// Runs a build off the caller's thread; a dedicated below-normal thread by default. Tests pass
    /// their own to control when it runs.
    /// </param>
    /// <param name="idleLifetime">How long a ready spare nobody claims is kept (null: for good).</param>
    /// <param name="onExpired">After an expired spare is disposed (the daemon trims its memory then).</param>
    public SpareHostPool(Func<SpareHostSpec, TSpare> build, Action<Action>? startBuild = null,
        TimeSpan? idleLifetime = null, TimeProvider? time = null, Action? onExpired = null)
    {
        _build = build;
        _startBuild = startBuild ?? StartOnDedicatedThread;
        _idleLifetime = idleLifetime;
        _time = time ?? TimeProvider.System;
        _onExpired = onExpired;
    }

    /// <summary>
    /// Under the lock: (re)starts the ready spare's idle clock, or stops it when there is none. A spare that outlives it is
    /// disposed (<see cref="SpareHostPool.IdleLifetime"/>); nothing refills until the next connect asks.
    /// </summary>
    private void ArmExpiryLocked()
    {
        _expiry?.Dispose();
        _expiry = null;
        if (_ready is not { } ready || _idleLifetime is not { } lifetime || _disposed) return;
        _expiry = _time.CreateTimer(_ => _expiryGuard.Invoke(() => Expire(ready)), null, lifetime, Timeout.InfiniteTimeSpan);
    }

    private void Expire(Entry entry)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_ready, entry)) return;
            _ready = null;
            _expiry?.Dispose();
            _expiry = null;
        }
        ServerLog.Log($"spare PowerShell host unclaimed for {_idleLifetime?.TotalMinutes:0} min; disposed (the next tab builds its own)", "spare");
        DisposeInBackground(entry.Spare);
        _onExpired?.Invoke();
    }

    /// <summary>For tests and diagnostics: whether a spare is ready, and whether one is building.</summary>
    internal (bool Ready, bool Building) Snapshot() { lock (_lock) return (_ready is not null, _pending is not null); }

    /// <summary>
    /// A connect is getting a host. No spare build starts until every such scope has ended; the
    /// last one to end starts one for the latest spec a connect recorded (<see cref="Demand.End"/>).
    /// </summary>
    public Demand BeginDemand()
    {
        lock (_lock) _demand++;
        return new Demand(this);
    }

    internal sealed class Demand : IDisposable
    {
        private SpareHostPool<TSpare>? _pool;
        public Demand(SpareHostPool<TSpare> pool) => _pool = pool;

        /// <summary>
        /// Ends the demand (once; later calls do nothing), recording the spec the next spare
        /// should be built for. Null records nothing — a failed connect is no evidence of what the
        /// next one wants.
        /// </summary>
        public void End(SpareHostSpec? wanted) => Interlocked.Exchange(ref _pool, null)?.EndDemand(wanted);

        public void Dispose() => End(null);
    }

    private void EndDemand(SpareHostSpec? wanted)
    {
        lock (_lock)
        {
            _demand--;
            if (wanted is not null) _wanted = wanted;
        }
        MaybeRefill();
    }

    /// <summary>
    /// The spare, if one matching <paramref name="spec"/> is ready or being built; null to build
    /// fresh. A ready spare that does not match is discarded.
    /// </summary>
    public async Task<TSpare?> TryTakeAsync(SpareHostSpec spec, TimeSpan maxWait,
        CancellationToken cancellationToken)
    {
        Entry? stale = null;
        Pending? claimed = null;
        lock (_lock)
        {
            if (_disposed) return null;
            if (_ready is { } ready)
            {
                _ready = null;
                ArmExpiryLocked();
                if (ready.Spec.Matches(spec) && ready.RcFingerprint == spec.RcFingerprint())
                    return ready.Spare;
                stale = ready;
            }
            else if (_pending is { Claimed: false } pending && pending.Spec.Matches(spec))
            {
                pending.Claimed = true;
                claimed = pending;
            }
        }

        if (stale is not null)
        {
            ServerLog.Log("spare PowerShell host did not match the connect (~/.psbashrc or parameters " +
                "changed); discarded", "spare");
            DisposeInBackground(stale.Spare);
            return null;
        }
        if (claimed is null) return null;

        Boost(claimed);
        Entry? delivered;
        try
        {
            delivered = await claimed.Done.Task.WaitAsync(maxWait, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            Entry? late = null;
            lock (_lock)
            {
                claimed.Claimed = false;
                // Delivered between the timeout and this lock: it is ours after all.
                if (claimed.Done.Task.IsCompletedSuccessfully) late = claimed.Done.Task.Result;
            }
            if (ex is OperationCanceledException)
            {
                if (late is not null) Park(late);
                throw;
            }
            if (late is null)
            {
                ServerLog.Log($"spare PowerShell host still building after {maxWait.TotalSeconds:0}s; " +
                    "building a fresh one", "spare");
                return null;
            }
            delivered = late;
        }

        if (delivered is null) return null;
        // Built from the spec it was claimed under, but the rc may have changed while it built.
        if (delivered.RcFingerprint != spec.RcFingerprint())
        {
            ServerLog.Log("spare PowerShell host's ~/.psbashrc changed while it was building; discarded", "spare");
            DisposeInBackground(delivered.Spare);
            return null;
        }
        return delivered.Spare;
    }

    private void MaybeRefill()
    {
        Pending pending;
        lock (_lock)
        {
            if (_disposed || _demand > 0 || _ready is not null || _pending is not null || _wanted is null)
                return;
            pending = new Pending(_wanted);
            _pending = pending;
        }
        try
        {
            _startBuild(() => RunBuild(pending));
        }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault("spare host start", ex);
            lock (_lock)
            {
                if (_pending == pending) _pending = null;
                pending.Done.TrySetResult(null);
            }
        }
    }

    private void RunBuild(Pending pending)
    {
        lock (_lock) pending.Builder = Thread.CurrentThread;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Entry? built = null;
        try
        {
            // Before the build: see SpareHostSpec.RcFingerprint for why the order matters.
            var fingerprint = pending.Spec.RcFingerprint();
            built = new Entry(_build(pending.Spec), pending.Spec, fingerprint);
            ServerLog.Log($"spare PowerShell host built in {sw.ElapsedMilliseconds}ms", "spare");
        }
        catch (Exception ex)
        {
            // Not retried here: a build that fails will likely fail again, and a retry loop would
            // spin. The next connect's demand starts the next attempt.
            RpcErrorScrub.LogFault("spare host build", ex);
        }

        TSpare? discard = null;
        lock (_lock)
        {
            if (_pending == pending) _pending = null;
            pending.Builder = null;
            if (built is null)
            {
                pending.Done.TrySetResult(null);
            }
            else if (_disposed)
            {
                discard = built.Spare;
                pending.Done.TrySetResult(null);
            }
            else if (pending.Claimed)
            {
                pending.Done.TrySetResult(built);
            }
            else if (_ready is null)
            {
                _ready = built;
                ArmExpiryLocked();
                pending.Done.TrySetResult(null);
            }
            else
            {
                discard = built.Spare;
                pending.Done.TrySetResult(null);
            }
        }
        discard?.Dispose();
    }

    /// <summary>Returns a spare nobody will adopt to the pool, or disposes it.</summary>
    private void Park(Entry entry)
    {
        lock (_lock)
        {
            if (!_disposed && _ready is null)
            {
                _ready = entry;
                ArmExpiryLocked();
                return;
            }
        }
        DisposeInBackground(entry.Spare);
    }

    private void Boost(Pending pending)
    {
        lock (_lock)
        {
            if (pending.Builder is not { } builder) return;
            try
            {
                if (builder.Priority < Thread.CurrentThread.Priority)
                    builder.Priority = Thread.CurrentThread.Priority;
            }
            catch (Exception ex) when (ex is ThreadStateException or PlatformNotSupportedException) { }
        }
    }

    /// <remarks>
    /// The thread lowers its own priority once it runs. Start returns only after the new thread has run, and the caller is
    /// a connect that already has its session: started low, on a machine with no core to spare, it kept that connect
    /// unanswered for 43 s.
    /// </remarks>
    private static void StartOnDedicatedThread(Action build) =>
        new Thread(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            build();
        })
        {
            IsBackground = true,
            Name = "ps-spare-host",
        }.Start();

    private static void DisposeInBackground(TSpare spare) => _ = Task.Run(spare.Dispose);

    /// <summary>
    /// Disposes the ready spare. One still building disposes itself when it finishes (its builder
    /// sees the flag under the lock), so nothing is leaked and shutdown does not wait for it.
    /// </summary>
    public void Dispose()
    {
        Entry? ready;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ready = _ready;
            _ready = null;
            _expiry?.Dispose();
            _expiry = null;
        }
        ready?.Spare.Dispose();
    }
}
