using BeagleTerm.SessionServer.Projects;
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
/// and what a set of keywords means. One per daemon process (<see cref="Current"/>, set by <c>Program</c> for every real
/// daemon, the local one and a WSL or SSH host's alike — a test, a runspace host or the GUI has none, so nothing they do writes the user's records); shells and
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
        Func<string, bool>? directoryExists = null, SmartCdFoldersAbove? foldersAbove = null)
    {
        _directoryExists = directoryExists ?? Directory.Exists;
        _store = store;
        _pathVariable = pathVariable ?? (() => Environment.GetEnvironmentVariable("PATH"));
        _home = FrecencyStore.Normalize(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _time = time ?? TimeProvider.System;
        FoldersAbove = foldersAbove ?? new SmartCdFoldersAbove(_directoryExists, _time);
        _worker = Task.Run(DrainAsync);
    }

    /// <summary>The engine a real daemon runs: its record beside its other data.</summary>
    internal static SmartCdEngine CreateForDaemon() =>
        new(new FrecencyStore(Utilities.BeagleTermPaths.SmartCdPath));

    /// <summary>
    /// Turns the smart cd on in this process, which is a real daemon. Called before its <see cref="SessionServer"/> is
    /// built (the constructor connects the projects and the other hosts), and after a live upgrade's handover is received
    /// (the donor has saved its last visits by then, and the record is read here).
    /// </summary>
    internal static void StartForDaemon() => Current = CreateForDaemon();

    internal FrecencyStore Store => _store;

    /// <summary>The folders a word names in the directories above.</summary>
    internal SmartCdFoldersAbove FoldersAbove { get; }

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

    /// <summary>The projects this host's daemon knows (<see cref="ProjectRegistry.List"/>); null for none.</summary>
    internal Func<IReadOnlyList<ProjectEntry>>? Projects { get; set; }

    /// <summary>
    /// Every other host's records for some words (<see cref="SmartCdRpcHandler.ForwardLookupAsync"/>, through the
    /// window); null when this daemon has no window to ask.
    /// </summary>
    internal Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<SmartCdRemoteHost>>>? OtherHosts { get; set; }

    /// <summary>
    /// What <paramref name="words"/> mean from <paramref name="cwd"/> (<see cref="SmartCdResolver"/>), gathered from this
    /// host's frecency database, project registry and the directories above, and from every other host the window reaches. The shell has
    /// already found that the words are not a directory.
    /// </summary>
    public async Task<SmartCdResolution> ResolveAsync(IReadOnlyList<string> words, string? cwd, bool interactive,
        CancellationToken ct)
    {
        if (!Enabled) return SmartCdResolution.Nothing;
        // Asked at once, beside this host's own lookup: a host that is slow costs its own budget, not this one's.
        var others = AskOtherHostsAsync(words, ct);
        var foldersAbove = FoldersAbove.FindAsync(words, cwd, all: interactive, ct);
        var zoxide = Zoxide is not null;
        var matches = await CandidatesAsync(words, cwd, interactive ? SmartCdResolver.MaxChoices : 20, ct).ConfigureAwait(false);
        var frecency = matches
            .Select(m => new SmartCdCandidate(m.Path, zoxide ? SmartCdSources.Zoxide : SmartCdSources.Frecency, m.Score))
            .ToList();
        var known = new Dictionary<string, double>(FrecencyStore.PathComparer);
        foreach (var m in matches) known.TryAdd(m.Path.TrimEnd('/', '\\'), m.Score);
        var here = FrecencyStore.Normalize(cwd);

        var projects = LocalProjects().Select(p => (p, (SmartCdHost?)null)).ToList();
        var remoteScores = new Dictionary<(string, string), double>();
        var remoteFrecency = new List<SmartCdCandidate>();
        foreach (var remote in await others.ConfigureAwait(false))
        {
            var host = new SmartCdHost(remote.HostKey, remote.Kind, remote.Uri, remote.Label);
            foreach (var (entry, scores) in remote.Projects)
            {
                projects.Add((entry, host));
                foreach (var (path, score) in scores) remoteScores[(host.Key, path)] = score;
            }
            remoteFrecency.AddRange(remote.Places.Select(p => new SmartCdCandidate(p.Path, SmartCdSources.Frecency, p.Score, Host: host)));
        }

        return SmartCdResolver.Decide(words, frecency,
            c => c.Host is { } h
                ? remoteScores.GetValueOrDefault((h.Key, c.Path))
                : known.TryGetValue(c.Path.TrimEnd('/', '\\'), out var s) ? s : _store.ScoreOfPath(c.Path),
            projects,
            interactive,
            c => !c.IsLocal || (_directoryExists(c.Path) && (here is null || !FrecencyStore.PathComparer.Equals(FrecencyStore.Normalize(c.Path), here))),
            remoteFrecency,
            (await foldersAbove.ConfigureAwait(false)).Select(p => new SmartCdCandidate(p, SmartCdSources.Above, 0)).ToList());
    }

    private async Task<IReadOnlyList<SmartCdRemoteHost>> AskOtherHostsAsync(IReadOnlyList<string> words, CancellationToken ct)
    {
        if (OtherHosts is not { } ask || words.Count == 0) return [];
        try { return await ask(words, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return []; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"smart cd: other hosts could not be asked: {ex.GetType().Name}");
            return [];
        }
    }

    private IReadOnlyList<ProjectEntry> LocalProjects()
    {
        try { return Projects?.Invoke() ?? []; }
        catch (Exception ex) { ServerLog.Log($"smart cd: projects could not be listed: {ex.GetType().Name}"); return []; }
    }

    /// <summary>
    /// What THIS host's records say <paramref name="words"/> could mean, for a <c>cd</c> typed on another host
    /// (<c>smartcd.lookup</c>): its projects whose name or checkouts match — each existing checkout with this host's
    /// score for it — and its frecency matches. Nothing when the smart cd is off here.
    /// </summary>
    internal async Task<object> LookupForOtherHostAsync(IReadOnlyList<string> words, CancellationToken ct)
    {
        if (!Enabled || words.Count == 0) return new { projects = Array.Empty<object>(), places = Array.Empty<object>() };
        var matches = await CandidatesAsync(words, null, SmartCdResolver.MaxChoices, ct).ConfigureAwait(false);
        var lowered = words.Select(w => w.ToLowerInvariant()).ToArray();
        var projects = LocalProjects()
            .Where(p => lowered.All(w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase))
                || p.Checkouts.Any(c => FrecencyStore.Matches(c.Root, lowered)))
            .Take(SmartCdRpcHandler.MaxProjects)
            .Select(p => new
            {
                name = p.Name,
                key = p.Key,
                roots = p.Checkouts.Where(c => _directoryExists(c.Root)).Take(ProjectRegistry.MaxCheckouts).Select(c => new
                {
                    path = c.Root,
                    score = matches.FirstOrDefault(m => FrecencyStore.PathComparer.Equals(m.Path, c.Root))?.Score ?? _store.ScoreOfPath(c.Root),
                    lastActive = c.LastActive,
                }).ToList(),
            })
            .Where(p => p.roots.Count > 0)
            .ToList();
        return new { projects, places = matches.Select(m => new { path = m.Path, score = m.Score }).ToList() };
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
