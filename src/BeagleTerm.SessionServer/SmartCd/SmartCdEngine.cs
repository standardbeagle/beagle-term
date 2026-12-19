using System.Threading.Channels;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>The user's choice in Settings › Console › Smart cd (<c>sm.connect {smartCd}</c>).</summary>
internal enum SmartCdMode
{
    /// <summary>zoxide when the host has it, else the built-in record (the default).</summary>
    On,
    /// <summary>Plain <c>cd</c>: nothing is recorded or looked up.</summary>
    Off,
    /// <summary>zoxide when the host has it; nothing otherwise.</summary>
    ZoxideOnly,
}

/// <summary>
/// The daemon's smart <c>cd</c> (docs/features/smart-cd.md): which database answers on this host, what a visit records,
/// and what a set of keywords means. One per daemon process (<see cref="Current"/>, set by <c>Program</c> for a real
/// daemon only — a test, a runspace host or the GUI has none, so nothing they do writes the user's records); shells and
/// the UI only pass it facts: a directory a session moved to, or the words typed after <c>cd</c>.
///
/// <para>
/// Visits are queued (<see cref="NoteVisit"/>) and written by one worker, never on the caller: a visit is noted from the
/// command path and from a terminal's OSC 7, and <c>zoxide add</c> is a process start. The queue is bounded and drops
/// the oldest visit when full — a missed visit costs one point of rank, a blocked command costs the user.
/// </para>
/// </summary>
internal sealed class SmartCdEngine : IDisposable
{
    /// <summary>The setting's words on the wire.</summary>
    internal const string ModeOn = "on", ModeOff = "off", ModeZoxideOnly = "zoxide";

    private static readonly TimeSpan LocateTtl = TimeSpan.FromSeconds(30);

    private readonly FrecencyStore _store;
    private readonly Func<string?> _pathVariable;
    private readonly string? _home;
    private readonly TimeProvider _time;
    private readonly Func<string, bool> _directoryExists;
    private readonly Channel<string> _visits = Channel.CreateBounded<string>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly Lock _locateLock = new();
    private (string? Path, DateTime At)? _located;
    private string? _lastVisit;
    private int _mode = (int)SmartCdMode.On;

    /// <summary>This daemon's engine; null outside a real daemon.</summary>
    internal static SmartCdEngine? Current { get; set; }

    public SmartCdEngine(FrecencyStore store, Func<string?>? pathVariable = null, string? home = null, TimeProvider? time = null,
        Func<string, bool>? directoryExists = null)
    {
        _directoryExists = directoryExists ?? Directory.Exists;
        _store = store;
        _pathVariable = pathVariable ?? (() => Environment.GetEnvironmentVariable("PATH"));
        _home = FrecencyStore.Normalize(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _time = time ?? TimeProvider.System;
        _worker = Task.Run(DrainAsync);
    }

    /// <summary>The engine a real daemon runs: its record beside its other data.</summary>
    internal static SmartCdEngine CreateForDaemon() =>
        new(new FrecencyStore(Utilities.BeagleTermPaths.SmartCdPath));

    internal FrecencyStore Store => _store;

    public SmartCdMode Mode
    {
        get => (SmartCdMode)Volatile.Read(ref _mode);
        set => Volatile.Write(ref _mode, (int)value);
    }

    /// <summary>Applies the setting's word; anything unknown leaves the mode as it was.</summary>
    internal void ApplySetting(string? value)
    {
        if (ParseMode(value) is { } mode) Mode = mode;
    }

    internal static SmartCdMode? ParseMode(string? value) => value switch
    {
        ModeOn => SmartCdMode.On,
        ModeOff => SmartCdMode.Off,
        ModeZoxideOnly => SmartCdMode.ZoxideOnly,
        _ => null,
    };

    /// <summary>This host's zoxide, looked up again at most every <see cref="LocateTtl"/> (so an install is noticed).</summary>
    internal ZoxideClient? Zoxide
    {
        get
        {
            var now = _time.GetUtcNow().UtcDateTime;
            lock (_locateLock)
            {
                if (_located is not { } l || now - l.At > LocateTtl)
                    _located = (ZoxideClient.Locate(_pathVariable()), now);
                return _located.Value.Path is { } p ? new ZoxideClient(p) : null;
            }
        }
    }

    /// <summary>Which database answers now: <c>zoxide</c>, <c>builtin</c>, or <c>none</c> (off, or zoxide-only without it).</summary>
    public string Backend => Mode switch
    {
        SmartCdMode.Off => "none",
        _ when Zoxide is not null => "zoxide",
        SmartCdMode.On => "builtin",
        _ => "none",
    };

    public bool Enabled => Backend != "none";

    /// <summary>A session moved to <paramref name="path"/>: recorded behind the caller. Repeats of the last visit are one.</summary>
    public void NoteVisit(string? path)
    {
        if (Mode == SmartCdMode.Off || FrecencyStore.Normalize(path) is not { } key) return;
        if (Interlocked.Exchange(ref _lastVisit, key) is { } last && FrecencyStore.PathComparer.Equals(last, key)) return;
        _visits.Writer.TryWrite(key);
    }

    /// <summary>
    /// The directories <paramref name="keywords"/> could mean on this host, best first, never <paramref name="cwd"/>.
    /// Empty when the smart cd is off or has no database here.
    /// </summary>
    public async Task<IReadOnlyList<FrecencyMatch>> CandidatesAsync(IReadOnlyList<string> keywords, string? cwd, int limit,
        CancellationToken ct)
    {
        if (Mode == SmartCdMode.Off || limit <= 0) return [];
        if (Zoxide is { } zoxide) return await zoxide.ListAsync(keywords, cwd, limit, ct).ConfigureAwait(false);
        return Mode == SmartCdMode.On ? _store.Query(keywords, cwd, limit) : [];
    }

    /// <summary>The projects this host's daemon knows (<see cref="Projects.ProjectRegistry.List"/>); null for none.</summary>
    internal Func<IReadOnlyList<Projects.ProjectEntry>>? Projects { get; set; }

    /// <summary>
    /// What <paramref name="words"/> mean from <paramref name="cwd"/> (<see cref="SmartCdResolver"/>), gathered from this
    /// host's frecency database and project registry. The shell has already found that the words are not a directory.
    /// </summary>
    public async Task<SmartCdResolution> ResolveAsync(IReadOnlyList<string> words, string? cwd, bool interactive,
        CancellationToken ct)
    {
        if (!Enabled) return SmartCdResolution.Nothing;
        var zoxide = Zoxide is not null;
        var matches = await CandidatesAsync(words, cwd, interactive ? SmartCdResolver.MaxChoices : 20, ct).ConfigureAwait(false);
        var frecency = matches
            .Select(m => new SmartCdCandidate(m.Path, zoxide ? SmartCdSources.Zoxide : SmartCdSources.Frecency, m.Score))
            .ToList();
        var known = new Dictionary<string, double>(FrecencyStore.PathComparer);
        foreach (var m in matches) known.TryAdd(m.Path.TrimEnd('/', '\\'), m.Score);
        var here = FrecencyStore.Normalize(cwd);
        IReadOnlyList<Projects.ProjectEntry> projects;
        try { projects = Projects?.Invoke() ?? []; }
        catch (Exception ex) { ServerLog.Log($"smart cd: projects could not be listed: {ex.GetType().Name}"); projects = []; }
        return SmartCdResolver.Decide(words, frecency,
            c => c.IsLocal ? (known.TryGetValue(c.Path.TrimEnd('/', '\\'), out var s) ? s : _store.ScoreOfPath(c.Path)) : 0,
            projects.Select(p => (p, (string?)null, (string?)null)).ToList(),
            interactive,
            c => !c.IsLocal || (_directoryExists(c.Path) && (here is null || !FrecencyStore.PathComparer.Equals(FrecencyStore.Normalize(c.Path), here))));
    }

    private async Task DrainAsync()
    {
        try
        {
            await foreach (var path in _visits.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try { await RecordAsync(path, _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex) { ServerLog.Log($"smart cd: a visit could not be recorded: {ex.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) { /* stopping */ }
    }

    private async Task RecordAsync(string path, CancellationToken ct)
    {
        var mode = Mode;
        if (mode == SmartCdMode.Off) return;
        // Noted from a terminal's report under its output lock, where the disk is not touched: checked here.
        if (!_directoryExists(path)) return;
        // The built-in record is kept whenever the setting allows it, zoxide or not: it is what a cross-host lookup reads.
        // Home is left out, as zoxide leaves it out by default (_ZO_EXCLUDE_DIRS): it is where every shell starts.
        if (mode == SmartCdMode.On && (_home is null || !FrecencyStore.PathComparer.Equals(path, _home)))
            _store.Add(path);
        if (Zoxide is { } zoxide) await zoxide.AddAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>Test seam: waits until every visit queued so far has been recorded.</summary>
    internal async Task DrainForTestsAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_visits.Reader.Count > 0 && DateTime.UtcNow < deadline) await Task.Delay(10).ConfigureAwait(false);
        // The item being recorded has left the queue; give the worker a moment to finish it.
        await Task.Delay(50).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _visits.Writer.TryComplete();
        _stop.Cancel();
        try { _worker.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _store.Flush(TimeSpan.FromSeconds(2));
        _stop.Dispose();
    }
}
