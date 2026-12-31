using System.Collections.Concurrent;
using System.Diagnostics;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Terminals that outlive a session server that CRASHED (docs/design/live-upgrade.md §10.7). Two halves: while it runs,
/// a server leaves a <see cref="CrashNote"/> beside each of its terminals in the PTY host
/// (<see cref="WriteCrashNotesAsync"/>); and a server that starts and finds terminals nobody holds takes over the ones
/// with a note (<see cref="RecoverFromCrashAsync"/>), through the same <see cref="AdoptHandover"/> a live upgrade ends in.
/// A client therefore sees what it sees after an upgrade: the same process ids, a lineage that names the server that
/// went (<see cref="PredecessorInstanceIds"/>), and terminals it reattaches.
/// The same goes for a terminal on another computer, whose holder outlives the server as the PTY host does
/// (<see cref="RemoteHolders"/>; tests/Statewalk/models/checked/remote-terminal-recovery.kdl).
/// </summary>
public sealed partial class SessionServer
{
    /// <summary>One try at the terminals a crash left.</summary>
    internal static readonly TimeSpan CrashRecoveryBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The whole recovery, at start, before a client is served, while the host runs and gives nothing up. Serving without
    /// the terminals is worse than serving late: a window that connects finds a server that knows none of its sessions,
    /// opens new ones, and shows an empty terminal where a program is running. It shows a late server as one that is
    /// starting. What has not answered by then is retried while serving.
    /// </summary>
    internal TimeSpan CrashRecoveryWait { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>One terminal: attach it and read what its last server had already been sent.</summary>
    internal static readonly TimeSpan CrashReplayBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a try waits for sessions the host says another client holds. The host learns that a server died when it
    /// reads the end of that server's pipe, which can be after it has answered the next server: taking "held" at its word
    /// left those terminals running with nobody to show or end them. Bounded, because the holder may be a server that lives.
    /// </summary>
    internal TimeSpan HolderGoneWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Set by the real daemon (<c>Program</c>): it leaves notes beside its terminals, so they survive its crash.</summary>
    internal bool CrashRecovery { get; set; }

    /// <summary>Tells the user when new terminals would not survive this server. Program only: the route to the PTY host is the process's.</summary>
    internal void SayWhenTerminalsWontSurvive() => PtyHostRouting.ReportTo(_hostNotices.TerminalHost, _hostNotices.TerminalHostNotLooked);

    /// <summary>Tells the user which choices the server before this one could not save. Once this one serves: until then that one may carry on, and save them.</summary>
    internal void SayWhichChoicesMayBeLost() => _hostNotices.ChoicesMayBeLost();

    /// <summary>
    /// It looks for a crashed predecessor's terminals at start. Not for a live upgrade's successor: what it finds unheld
    /// is what its donor is handing it at that moment.
    /// </summary>
    internal bool TakesCrashLeftovers { get; set; }

    private readonly ConcurrentDictionary<string, WrittenNote> _crashNotes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _crashNoteGate = new(1, 1);
    private Timer? _crashNoteTimer;
    private long _servingSince;
    /// <summary>
    /// What each taken-over terminal's note counts (<see cref="CrashNote.Attempts"/>), by process id. Per terminal: one
    /// number for all of them put an old one's count on terminals that had never been through a crash.
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _adoptedAttempts = new(StringComparer.Ordinal);

    /// <summary>The last note written for a terminal: its description without the screen (compared), and that screen with its offset.</summary>
    private sealed record WrittenNote(uint Session, string Facts, string? Screen, long Offset);

    /// <summary>Notes are written only when a test asks for one; its first <see cref="WriteCrashNotesAsync"/> waits for a pass that runs.</summary>
    internal void StopCrashNotesForTests() => _crashNoteTimer?.Dispose();

    private void StartCrashNotes()
    {
        if (!CrashRecovery || !CrashNotes.Enabled || (!PtyHostRouting.Enabled && RemoteHolders is null)) return;
        _servingSince = Environment.TickCount64;
        _crashNoteTimer ??= new Timer(_ => _ = WriteCrashNotesAsync(skipIfRunning: true), null, CrashNotes.Interval, CrashNotes.Interval);
        _processHandler.AttentionChanged = WriteCrashNotesOnceMoreAsync;
        _secretHandler.Lent = WriteCrashNotesOnceMoreAsync;
        // A live upgrade's successor never looked at the host for anyone else's terminals (its donor's were handed to it):
        // it looks once, after it serves, so a server beside it — or one that ended without a word — is not left unseen.
        if (!TakesCrashLeftovers) ScheduleHostScan();
    }

    /// <summary>
    /// One pass over the terminals in the host: writes the note of each whose facts or screen are due. Never throws.
    /// The timer skips its turn while a pass runs. Anyone else waits for that one and then makes its own, so what it was
    /// called for is written when it returns.
    /// </summary>
    internal async Task WriteCrashNotesAsync(bool skipIfRunning = false, Action? started = null)
    {
        // A handover in progress (or done) owns the terminals' state.
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _upgrading) == 1 || HandedOver) return;
        if (!await _crashNoteGate.WaitAsync(skipIfRunning ? TimeSpan.Zero : Timeout.InfiniteTimeSpan).ConfigureAwait(false)) return;
        try
        {
            started?.Invoke();
            var live = new HashSet<string>(StringComparer.Ordinal);
            // One host that is gone or silent costs only its own terminals their notes. The PTY host's come first.
            var silent = new HashSet<PtyHostClient>();
            foreach (var p in _processHandler.HandoverCandidates().Concat(_processHandler.PipeHandoverCandidates()).OrderBy(OnAnotherComputer))
            {
                if (p.Connection is not HostPtyConnection { Client: { IsClosed: false } client } host) continue;
                if (!client.Has(BeagleTerm.PtyHost.Protocol.PtyHostProtocol.Features.Note)) continue;
                live.Add(p.Id);
                if (silent.Contains(client)) continue;
                try { await WriteCrashNoteAsync(p, host, client).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or TimeoutException or PtyHostRequestException or OperationCanceledException)
                {
                    if (client.IsClosed) continue;
                    if (ex is TimeoutException) silent.Add(client);
                    ServerLog.Log($"crash-recovery: the note of {Short(p.Id)} was not written: {ex.GetType().Name}");
                }
            }
            foreach (var id in _crashNotes.Keys.Where(id => !live.Contains(id)).ToList()) _crashNotes.TryRemove(id, out _);
        }
        catch (Exception ex) { ServerLog.Log($"crash-recovery: writing notes failed: {ex.GetType().Name}: {ex.Message}"); }
        finally { _crashNoteGate.Release(); }
    }

    internal SemaphoreSlim CrashNoteGateForTests => _crashNoteGate;

    private readonly object _nextNotesLock = new();
    private Task? _nextNotes;

    /// <summary>
    /// A pass that starts after this call, shared by every caller until it starts: "Clear all" is one press per terminal,
    /// and each needs its own state written, not a pass of its own.
    /// </summary>
    internal Task WriteCrashNotesOnceMoreAsync()
    {
        lock (_nextNotesLock) return _nextNotes ??= Task.Run(PassAsync);

        async Task PassAsync()
        {
            var next = true;
            void Taken()
            {
                lock (_nextNotesLock)
                {
                    if (next) _nextNotes = null;
                    next = false;
                }
            }
            try { await WriteCrashNotesAsync(started: Taken).ConfigureAwait(false); }
            finally { Taken(); }
        }
    }

    private async Task WriteCrashNoteAsync(ManagedProcess p, HostPtyConnection host, PtyHostClient client)
    {
        var manager = ManagersToHand([p.Model.SessionManagerId]).FirstOrDefault() is { } handed
            ? handed with { WindowHeld = false } : null; // as the terminal's (NoteOf)

        _crashNotes.TryGetValue(p.Id, out var last);
        if (last is not null && last.Session != host.Session) last = null;
        if (!p.HasScreen)
        {
            await WritePipeNoteAsync(p, host, client, manager, last).ConfigureAwait(false);
            return;
        }

        var (screen, offset) = (last?.Screen, last?.Offset ?? 0);
        var screenDue = CrashNotes.ScreenDue(last?.Offset, host.Consumed, !Secrets.SecretLeaseCache.Process.Redaction.IsEmpty);
        if (screenDue && p.Pump.CheckpointScreen() is { } now) (screen, offset) = now;
        else if (last is null) return; // a secret's possible start is held back this instant: the next pass

        var note = NoteOf(p, host, manager);
        var facts = WithoutOutputTime(note).Write();
        if (last is not null && last.Offset == offset && string.Equals(last.Facts, facts, StringComparison.Ordinal)) return;

        var text = (note with { Process = note.Process with { Screen = screen, Host = new HostTerminal(host.PipeName, host.Session, offset) } }).Write();
        if (!await client.NoteAsync(host.Session, text, CancellationToken.None).ConfigureAwait(false))
        {
            // Too long (a huge scrollback of styled text), or the terminal is no longer ours. Without the screen it always fits.
            text = (note with { Process = note.Process with { Host = new HostTerminal(host.PipeName, host.Session, offset) } }).Write();
            if (!await client.NoteAsync(host.Session, text, CancellationToken.None).ConfigureAwait(false)) return;
        }
        _crashNotes[p.Id] = new WrittenNote(host.Session, facts, screen, offset);
    }

    /// <summary>What a note says of a process besides its output: the offset is filled in by who knows it.</summary>
    private CrashNote NoteOf(ManagedProcess p, HostPtyConnection host, HandedManager? manager)
    {
        var stable = Environment.TickCount64 - _servingSince >= CrashNotes.StableAfter.TotalMilliseconds;
        return new CrashNote
        {
            DaemonInstanceId = InstanceId,
            Lineage = PredecessorInstanceIds.Count > 0 ? [.. PredecessorInstanceIds] : null,
            Attempts = stable ? 0 : _adoptedAttempts.GetValueOrDefault(p.Id),
            Manager = manager,
            Process = ForNote(_processHandler.DescribeForHandover(p, -1, -1, screen: null, new HostTerminal(host.PipeName, host.Session, 0))),
        };
    }

    /// <summary>
    /// The note of a pipes process (<c>/claude</c>). Its conversation is in its transcript, where every chunk says where in
    /// the stream it ends, so the note holds only what the line protocol's readers knew at one place in it. Nothing waits
    /// for the file: what it has not taken yet when this server crashes, the host has. Written after every pass with output,
    /// not after a quarter of the ring as a screen is, because it is small.
    /// </summary>
    private async Task WritePipeNoteAsync(ManagedProcess p, HostPtyConnection host, PtyHostClient client, HandedManager? manager, WrittenNote? last)
    {
        CrashNote note;
        long offset;
        for (var tries = 1; ; tries++)
        {
            if (p.CheckpointPipeState() is not { } now) return;
            offset = now.Offset;
            note = NoteOf(p, host, manager);
            note = note with { Format = CrashNote.PipeFormat, Process = note.Process! with { PipeState = now.State } };
            // All of it of one moment: a turn that ended in between would end again on the next server.
            if (p.StandsAt(offset)) break;
            if (tries == 5) return; // the last note stands, and the next pass tries again
        }
        var facts = WithoutOutputTime(note).Write();
        if (last is not null && last.Offset == offset && string.Equals(last.Facts, facts, StringComparison.Ordinal)) return;

        var text = (note with { Process = note.Process! with { Host = new HostTerminal(host.PipeName, host.Session, offset) } }).Write();
        // Refused when the process is no longer ours, or in the middle of one huge line: the last note stands, and the next pass tries again.
        if (await client.NoteAsync(host.Session, text, CancellationToken.None).ConfigureAwait(false))
            _crashNotes[p.Id] = new WrittenNote(host.Session, facts, null, offset);
    }

    /// <summary>
    /// When output last arrived changes with every chunk and the next server learns it from the replay; when it last needed
    /// input moves with every tick of a wait, what an agent at rest has used with every look: none is a reason
    /// to write, but that the last look noted has got old (<see cref="HandedRest.NoteAge"/>).
    /// </summary>
    private static CrashNote WithoutOutputTime(CrashNote note) => note.Process is not { } p ? note
        : note with
        {
            Process = p with
            {
                Activity = p.Activity is { } activity ? activity with
                {
                    LastOutputAt = null,
                    Arrow = activity.Arrow is { } arrow ? arrow with { OutputAt = null } : null,
                    Answer = activity.Answer is { } answer ? answer with { OutputAt = null } : null,
                } : null,
                Rest = p.Rest?.ForNoteFacts(),
                Turn = p.Turn is { } turn ? turn with { LastNeedsInputAt = null } : null,
                PipeState = p.PipeState is { } pipe ? pipe with { LastOutputAt = null } : null,
            },
        };

    /// <summary>
    /// The user's unsent line moves with every key and is gone by the time a crash is over; and how long it is may be how
    /// long a password is, which no note keeps; how many keys were taken says the same. A held resume line may be typed after the note was written.
    /// </summary>
    internal static HandedProcess ForNote(HandedProcess p) => p with
    {
        Activity = p.Activity is { Draft: not null } activity ? activity with { Draft = null } : p.Activity,
        HeldResume = p.HeldResume is { } held ? held.LeftToUser() : null,
        TypedKeys = null,
        WindowHeld = false, // who held it when the note was written says little about when it is read
    };

    /// <summary>
    /// Called once this server owns the socket and before it accepts a client: the terminals the last server left
    /// behind without a word are taken over, and what cannot be is ended as it always was. The socket first, so of two
    /// servers started at once only the one that serves takes them. Never throws. Bounded by <see cref="CrashRecoveryWait"/> and
    /// one try: a terminal that has not answered by then is left running and asked again while this server serves.
    /// </summary>
    internal async Task RecoverFromCrashAsync()
    {
        try { await TakeOverAtStartAsync().ConfigureAwait(false); }
        finally
        {
            _crashRecoveryOver = true;
            // Only now: a look beside the start's own tries would adopt the same terminal twice.
            if (_holderScanDue) lock (_leftLock) StartScanTimer();
            _ = _follow.Schedule();
        }
    }

    /// <summary>Whether the terminals a start takes over are here: until then one that is not may still run.</summary>
    private volatile bool _crashRecoveryOver;

    private async Task TakeOverAtStartAsync()
    {
        var until = Environment.TickCount64 + (long)CrashRecoveryWait.TotalMilliseconds;
        var taken = new List<Recovered>();
        for (var attempt = 1; ; attempt++)
        {
            // Some answered: the host is well, and the rest get one more try. None did: it is the host that is slow.
            // A holder of remote terminals gets one try: this computer's terminals don't wait for another one's.
            var left = await TryRecoverAsync(taken, attempt == 1).ConfigureAwait(false);
            if (!left || Environment.TickCount64 >= until || (attempt > 1 && taken.Exists(t => t.Session.Place == PtyHostPlace))) break;
            await Task.Delay(200).ConfigureAwait(false);
        }
        _recoveredAtStart = true;
        NoteLeft([], []);
        if (taken.Count == 0) return;
        try
        {
            taken = [.. taken.OrderBy(r => r.Note.Process!.StartedAt)];
            foreach (var r in taken) _adoptedAttempts[r.Note.Process!.Id] = r.Note.Attempts;
            using var package = PackageOf(taken);
            AdoptHandover(package);
            GoOnWithWhatWasTakenOver();
            ServerLog.Log($"crash-recovery: session server {Short(package.Manifest.DonorInstanceId)} ended without a word; took over {taken.Count} terminal(s) it had running");
        }
        catch (Exception ex) { ServerLog.Log($"crash-recovery: failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    // ---- Where terminals outlive a server ------------------------------------------------------------------------

    /// <summary>
    /// A terminal and the program that holds it: the PTY host, or the holder of one connection to another computer. Each
    /// counts its sessions from its own start, so the number alone names several terminals.
    /// </summary>
    private readonly record struct HostSession(string Place, uint Session);

    /// <summary>The PTY host as a place, at whichever of its names it answers. A holder's place is its pipe.</summary>
    private const string PtyHostPlace = "";

    /// <summary>
    /// The pipes of the holders of remote terminals that run now (<see cref="RemoteTerminals.RemoteHolderLauncher.Running"/>).
    /// Null where there are none to look for. Program and tests set it: a test's server must not find the user's.
    /// </summary>
    internal Func<IReadOnlyList<string>>? RemoteHolders { get; set; }

    /// <summary>Null when they can't be looked up: some may run then.</summary>
    private IReadOnlyList<string>? HoldersNow()
    {
        try { return RemoteHolders?.Invoke() ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"crash-recovery: the holders of remote terminals could not be looked up: {ex.GetType().Name}");
            return null;
        }
    }

    private static Task<PtyHostClient?> ReachAsync(string place, CancellationToken ct) => place == PtyHostPlace
        ? PtyHostRouting.ExistingAsync(ct) : RemoteTerminals.RemoteHolderLauncher.FindAsync(place, ct);

    /// <summary>Whether the program at <paramref name="place"/> may still run. One that can't be looked up does: "gone" loses its terminals.</summary>
    private bool Runs(string place)
    {
        if (place == PtyHostPlace) return PtyHostRouting.HostRuns();
        try { return RemoteHolders?.Invoke().Contains(place) == true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Lets go of a holder nothing was taken from, now or when its last terminal ends: it ends only without a server.</summary>
    private static void DoneWith(string place, PtyHostClient? client)
    {
        if (place != PtyHostPlace && client is not null) _ = client.LeaveWhenUnusedAsync();
    }

    /// <summary>Whether another session server holds it. This one may have several connections to one holder.</summary>
    private bool IsHeldElsewhere(string place, PtyHostClient client, HostSessionInfo session) =>
        session.Attached && !client.Holds(session.Session)
        && (place == PtyHostPlace || !_processHandler.HoldsHostSession(place, session.Session));

    /// <summary>What the host holds, once no session is held by another server or <see cref="HolderGoneWait"/> has passed.</summary>
    private async Task<IReadOnlyList<HostSessionInfo>> ListOnceReleasedAsync(string place, PtyHostClient client, CancellationToken ct)
    {
        var until = Environment.TickCount64 + (long)HolderGoneWait.TotalMilliseconds;
        while (true)
        {
            var listed = await client.ListAsync(ct).ConfigureAwait(false);
            var held = listed.Count(s => IsHeldElsewhere(place, client, s));
            if (held == 0) return listed;
            if (Environment.TickCount64 >= until)
            {
                ServerLog.Log($"crash-recovery: {held} terminal(s) in the host are held by another session server; left to it, " +
                    "and taken over if it lets them go");
                NoteHeldElsewhere(place, client, listed);
                return listed;
            }
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One try, everywhere at once: adds what it takes over to <paramref name="taken"/>. True when something of the PTY host
    /// runs that did not answer. Never throws.
    /// </summary>
    private async Task<bool> TryRecoverAsync(List<Recovered> taken, bool holders)
    {
        var running = holders ? HoldersNow() : [];
        if (running is null) _holderScanDue = true; // looked for again once it serves (RecoverFromCrashAsync), and until then some may still run
        string[] places = [PtyHostPlace, .. running ?? []];
        foreach (var recovered in await Task.WhenAll(places.Select(TryRecoverAsync)).ConfigureAwait(false)) taken.AddRange(recovered);
        return _unread.ContainsKey(PtyHostPlace) || (_left.Keys.Any(l => l.Place == PtyHostPlace) && Runs(PtyHostPlace));
    }

    /// <summary>One try at what one place holds. What cannot be taken over is ended there. Never throws.</summary>
    private async Task<IReadOnlyList<Recovered>> TryRecoverAsync(string place)
    {
        using var budget = new CancellationTokenSource(CrashRecoveryBudget);
        PtyHostClient? client = null;
        try
        {
            client = await ReachAsync(place, budget.Token).ConfigureAwait(false);
            if (client is null)
            {
                NoteUnread(place, Runs(place));
                return [];
            }
            var unheld = (await ListOnceReleasedAsync(place, client, budget.Token).ConfigureAwait(false)).Where(s => !s.Attached).ToList();
            NoteUnread(place, false);
            var recovered = CrashNotes.Enabled
                ? await Task.WhenAll(unheld.Where(s => s.Noted).Select(s => TakeOverAsync(place, client, s, budget.Token))).ConfigureAwait(false)
                : [];
            var keep = recovered.Where(r => r is not Ended).Select(r => r.Session.Session).ToHashSet();
            foreach (var orphan in unheld.Where(s => !keep.Contains(s.Session)))
            {
                ServerLog.Log($"crash-recovery: ending terminal pid {orphan.Pid} (host session {orphan.Session}): no session server holds it and it cannot be taken over");
                client.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = orphan.Session });
            }
            var left = recovered.OfType<Left>().ToList();
            NoteLeft(left, _left.Keys.Where(l => l.Place == place).Except(left.Select(l => l.Session)).ToList());
            return [.. recovered.OfType<Recovered>()];
        }
        catch (Exception ex)
        {
            ServerLog.Log($"crash-recovery: a try failed: {ex.GetType().Name}: {ex.Message}");
            // A host that runs holds terminals this server knows nothing of: they are asked for again, never called lost.
            NoteUnread(place, Runs(place));
            return [];
        }
        finally { DoneWith(place, client); }
    }

    // ---- Terminals that did not answer at start: still running, and taken over as soon as they do ----------------

    /// <summary>How long between the tries this server makes by itself, and how long a request that asks for one waits.</summary>
    internal static readonly TimeSpan LeftRetryEvery = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LeftRequestWait = TimeSpan.FromSeconds(4);

    /// <summary>What a client is told about one. Shown as it is (ErrorSanitizer allowlists it as a daemon refusal).</summary>
    internal const string StillRunningMessage = "Still running. BeagleTerm hasn't reconnected to it yet, and keeps trying.";

    /// <summary>The process id of each, null when its note could not be read either.</summary>
    private readonly ConcurrentDictionary<HostSession, string?> _left = new();
    private readonly object _leftLock = new();
    /// <summary>The places that run and whose terminals could not be read: anything may still be running there.</summary>
    private readonly ConcurrentDictionary<string, byte> _unread = new(StringComparer.Ordinal);
    private volatile bool _recoveredAtStart;
    private bool NothingLeft => _left.IsEmpty && _unread.IsEmpty;
    /// <summary>As <see cref="NothingLeft"/>, of this computer's: what a holder of remote terminals has not said holds nothing here up.</summary>
    private bool NothingLeftHere => !_unread.ContainsKey(PtyHostPlace) && !_left.Keys.Any(l => l.Place == PtyHostPlace);
    private Task? _leftPass;
    private Task? _holderPass;
    /// <summary>Held while terminals are adopted, one lot at a time, and while an upgrade begins: none is adopted once it has chosen what it hands on.</summary>
    private readonly object _adoptLock = new();
    private Timer? _leftTimer;

    /// <summary>
    /// The terminals known to be running that this server does not hold yet, and whether there are more it cannot name.
    /// One taken over stays listed until its session manager is rebuilt too, and is then held. So a request reads this
    /// FIRST and what the server holds after it: the other way round, one taken over between the two reads is in neither,
    /// which a window reads as proof that it is gone.
    /// </summary>
    internal LeftTerminals LeftRunning
    {
        get
        {
            ReadingLeftForTests?.Invoke();
            var scanDue = _holderScanDue; // first, and then these: a pass names what is left before it clears either
            var unread = _unread.Keys.ToList();
            var left = _left.ToArray();
            bool Unnamed(bool remote) => unread.Any(p => p != PtyHostPlace == remote)
                || left.Any(l => l.Value is null && l.Key.Place != PtyHostPlace == remote);
            return new([.. left.Select(l => l.Value).OfType<string>()], Unnamed(remote: false),
                [.. left.Where(l => l.Key.Place != PtyHostPlace).Select(l => l.Value).OfType<string>()], scanDue || Unnamed(remote: true));
        }
    }

    /// <summary>Test seam: called as a request reads <see cref="LeftRunning"/>.</summary>
    internal Action? ReadingLeftForTests { get; set; }

    private void NoteUnread(string place, bool unread)
    {
        if (unread) _unread[place] = 0;
        else _unread.TryRemove(place, out _);
    }

    private void NoteLeft(IEnumerable<Left> left, IEnumerable<HostSession> done)
    {
        foreach (var session in done) _left.TryRemove(session, out _);
        foreach (var l in left) _left[l.Session] = l.ProcessId ?? _left.GetValueOrDefault(l.Session);
        lock (_leftLock)
        {
            if (NothingLeft)
            {
                _leftTimer?.Dispose();
                _leftTimer = null;
                _follow.Schedule();
            }
            else if (!_recoveredAtStart) return; // the start's own tries are not over
            else _leftTimer ??= new Timer(_ => _ = TakeOverLeftAsync(), null, LeftRetryEvery, LeftRetryEvery);
        }
    }

    /// <summary>
    /// For a request that concerns terminals (a list, a reconcile, an attach: the window's Retry): another try now, waited
    /// for briefly. At once when nothing was left on this computer: a holder of remote terminals is tried, and not waited for
    /// (<c>process.recovered</c> tells the windows).
    /// </summary>
    internal async Task RetryLeftAsync(CancellationToken ct)
    {
        if (NothingLeft) return;
        var wait = !NothingLeftHere;
        var pass = TakeOverLeftAsync();
        if (!wait) return;
        try { await pass.WaitAsync(LeftRequestWait, ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    /// <summary>
    /// One try at everything left, shared by all who ask meanwhile. Never throws, and never ends a terminal. Ends once the PTY
    /// host was asked: the holders of remote terminals are asked beside it, each on its own.
    /// </summary>
    private Task TakeOverLeftAsync()
    {
        lock (_leftLock)
        {
            if (_holderPass is not { IsCompleted: false }) _holderPass = Task.Run(() => PassAsync(HoldersAsync));
            return _leftPass is { IsCompleted: false } running ? running : _leftPass = Task.Run(() => PassAsync(HostAsync));
        }

        async Task HostAsync()
        {
            var scan = _scanHost;
            if (NothingLeftHere && !scan && !_heldElsewhere.Keys.Any(h => h.Place == PtyHostPlace)) return;
            var read = await PassOverAsync(PtyHostPlace, scan).ConfigureAwait(false);
            if (scan && read) Scanned(host: true);
            NoteLeft([], []);
        }

        async Task HoldersAsync()
        {
            var scan = _scanHolders;
            var running = scan ? HoldersNow() : [];
            var places = _unread.Keys.Concat(_left.Keys.Select(l => l.Place)).Concat(_heldElsewhere.Keys.Select(h => h.Place))
                .Concat(running ?? []).Where(p => p != PtyHostPlace).Distinct(StringComparer.Ordinal).ToList();
            if (places.Count == 0 && !scan) return;
            await Task.WhenAll(places.Select(async place =>
            {
                // It is asked again as one that did not answer: the look at the others is not repeated for it.
                if (!await PassOverAsync(place, scan).ConfigureAwait(false) && scan && Runs(place)) NoteUnread(place, true);
            })).ConfigureAwait(false);
            // After every holder was looked at: until then a terminal nobody named may run in one of them.
            if (scan && running is not null && !PassMayNotGoOn) Scanned(host: false);
            NoteLeft([], []);
        }

        async Task PassAsync(Func<Task> pass)
        {
            try
            {
                if (!PassMayNotGoOn) await pass().ConfigureAwait(false);
            }
            catch (Exception ex) { ServerLog.Log($"crash-recovery: another try failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private bool PassMayNotGoOn => Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _upgrading) == 1 || HandedOver;

    /// <summary>One pass over what one place holds. True when it was read, or does not run. Never throws.</summary>
    private async Task<bool> PassOverAsync(string place, bool scan)
    {
        PtyHostClient? client = null;
        try
        {
            // Before anything is attached: what is adopted waits for this rebuild (AdoptAsync).
            await _handoverRebuild.ConfigureAwait(false);
            using var budget = new CancellationTokenSource(CrashRecoveryBudget);
            client = await ReachAsync(place, budget.Token).ConfigureAwait(false);
            if (client is null)
            {
                if (Runs(place)) return false;
                var all = _left.Where(l => l.Key.Place == place).ToArray(); // gone, with all it held
                // Not the PTY host's: this also says "does not run" of one whose protocol this build cannot speak.
                if (place != PtyHostPlace) foreach (var held in _heldElsewhere.Keys.Where(h => h.Place == place).ToList()) _heldElsewhere.TryRemove(held, out _);
                NoteUnread(place, false);
                NoteLeft([], [.. all.Select(l => l.Key)]);
                await _messageHandler.OnNeverTakenOverAsync([.. all.Select(l => l.Value).OfType<string>()]).ConfigureAwait(false);
                return true;
            }
            var unread = _unread.ContainsKey(place) || scan;
            // Only watching for another server's terminals: what it holds now is the answer, not something to wait out.
            var listed = !_unread.ContainsKey(place) && !_left.Keys.Any(l => l.Place == place)
                ? await client.ListAsync(budget.Token).ConfigureAwait(false)
                : await ListOnceReleasedAsync(place, client, budget.Token).ConfigureAwait(false);
            HostSession In(HostSessionInfo s) => new(place, s.Session);
            // A scan takes what nobody holds and carries a note, as a cold start does: a server that ended without a word left it.
            var waiting = listed.Where(s => !s.Attached
                && (_left.ContainsKey(In(s)) || (unread && s.Noted) || (s.Noted && _heldElsewhere.ContainsKey(In(s))))).ToList();
            var released = waiting.Count(s => _heldElsewhere.ContainsKey(In(s)));
            var gone = _left.Keys.Where(l => l.Place == place).Except(waiting.Select(In)).ToList();
            var tried = await Task.WhenAll(waiting.Select(s => TakeOverAsync(place, client, s, budget.Token))).ConfigureAwait(false);
            var taken = tried.OfType<Recovered>().ToList();
            if (PassMayNotGoOn)
            {
                foreach (var t in taken) t.Connection.ReleaseToHost();
                return false;
            }
            // It comes only with its exit code and last screen: told now, as it reads no mail once it is here.
            await _messageHandler.OnNeverTakenOverAsync([.. taken.Where(r => r.Exited).Select(r => r.Note.Process!.Id)]).ConfigureAwait(false);
            if (taken.Count > 0)
            {
                if (!await AdoptAsync(taken).ConfigureAwait(false)) return false;
                ServerLog.Log(released > 0
                    ? $"crash-recovery: took over {taken.Count} terminal(s); {released} of them another session server had held until it let them go"
                    : $"crash-recovery: took over {taken.Count} terminal(s) that had not answered at start");
            }
            // What still runs unheld is named before the host counts as read and before what another server let go is
            // dropped: at no moment may a request find nothing left while one of them runs.
            foreach (var l in tried.OfType<Left>()) _left[l.Session] = l.ProcessId ?? _left.GetValueOrDefault(l.Session);
            NoteHeldElsewhere(place, client, listed);
            NoteUnread(place, false);
            // One another server holds now has not ended.
            var ended = gone.Except(listed.Select(In)).Concat(tried.OfType<Ended>().Select(t => t.Session))
                .Select(s => _left.GetValueOrDefault(s)).OfType<string>().ToList();
            NoteLeft(tried.OfType<Left>(), gone.Concat(tried.Where(t => t is not Left).Select(t => t.Session)));
            await _messageHandler.OnNeverTakenOverAsync(ended).ConfigureAwait(false);
            // A window that asked meanwhile was told they run and left them as they were: it attaches them now by itself.
            if (taken.Count > 0)
                await NotifyAllBoundedAsync(_clients.Values.ToArray(), JsonRpcProtocol.SerializeNotification("process.recovered",
                    new { processIds = taken.Select(r => r.Note.Process!.Id).ToArray() }), ShutdownNotifyBound).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"crash-recovery: another try failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally { DoneWith(place, client); }
    }

    /// <summary>
    /// Adopts what one place gave up, and waits until its session managers are rebuilt. AdoptHandover starts a rebuild of its
    /// own, and places are looked at side by side: one lot at a time. False when an upgrade has begun or this server ends
    /// meanwhile: the terminals are let go in their host, each with its note, for whoever serves next.
    /// </summary>
    private async Task<bool> AdoptAsync(IReadOnlyList<Recovered> taken)
    {
        while (true)
        {
            await _handoverRebuild.ConfigureAwait(false);
            lock (_adoptLock)
            {
                if (PassMayNotGoOn)
                {
                    foreach (var t in taken) t.Connection.ReleaseToHost();
                    return false;
                }
                if (!_handoverRebuild.IsCompleted) continue;
                foreach (var r in taken) _adoptedAttempts[r.Note.Process!.Id] = r.Note.Attempts;
                var lineage = PredecessorInstanceIds;
                using var package = PackageOf(taken);
                AdoptHandover(package);
                GoOnWithWhatWasTakenOver();
                PredecessorInstanceIds = [.. lineage.Concat(PredecessorInstanceIds).Distinct(StringComparer.Ordinal)];
            }
            await _handoverRebuild.ConfigureAwait(false);
            return true;
        }
    }

    /// <summary>
    /// Host sessions another session server held at this server's last look. Two servers for one instance should never
    /// run, and one that finds itself displaced keeps its terminals until it is stopped (<see cref="CheckEndpointAsync"/>):
    /// stopped, it lets them go in the host, each with its note, and the server that serves the path takes them over
    /// here instead of leaving them running with nobody to show or end them until the next cold start.
    /// </summary>
    private readonly ConcurrentDictionary<HostSession, byte> _heldElsewhere = new();
    private Timer? _heldTimer;
    private Timer? _scanTimer;
    private volatile bool _scanHost;
    /// <summary>That look is still to come: terminals nobody named may run in the host until then.</summary>
    private volatile bool _hostScanDue;
    /// <summary>The same for the holders of remote terminals: the donor hands on what it holds, and does not wait for one that is silent.</summary>
    private volatile bool _scanHolders;
    private volatile bool _holderScanDue;

    /// <summary>How often the host is asked whether another server let its terminals go.</summary>
    internal TimeSpan HeldElsewhereRetryEvery { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long after it serves a live upgrade's successor first looks at the host for anyone else's terminals.</summary>
    internal TimeSpan HostScanDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Test seam: the host sessions this server is watching for another server to let go.</summary>
    internal IReadOnlyCollection<uint> HeldElsewhereForTests => [.. _heldElsewhere.Keys.Select(h => h.Session)];

    private void NoteHeldElsewhere(string place, PtyHostClient client, IReadOnlyList<HostSessionInfo> listed)
    {
        foreach (var s in listed)
        {
            if (IsHeldElsewhere(place, client, s)) _heldElsewhere.TryAdd(new(place, s.Session), 0);
            else _heldElsewhere.TryRemove(new(place, s.Session), out _);
        }
        var present = listed.Select(s => s.Session).ToHashSet();
        foreach (var gone in _heldElsewhere.Keys.Where(k => k.Place == place && !present.Contains(k.Session)).ToList()) _heldElsewhere.TryRemove(gone, out _);
        lock (_leftLock)
        {
            if (_heldElsewhere.IsEmpty || Volatile.Read(ref _disposed) == 1) { _heldTimer?.Dispose(); _heldTimer = null; }
            else _heldTimer ??= new Timer(_ => _ = TakeOverLeftAsync(), null, HeldElsewhereRetryEvery, HeldElsewhereRetryEvery);
        }
    }

    private void ScheduleHostScan()
    {
        bool holders;
        try { holders = RemoteHolders?.Invoke() is { Count: > 0 }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { holders = true; }
        lock (_leftLock)
        {
            StartScanTimer();
            (_hostScanDue, _holderScanDue) = (true, holders);
            _recoveredAtStart = true; // this server has no tries at start: what does not answer the look is tried again after it
        }
    }

    /// <summary>
    /// Under <see cref="_leftLock"/>. Again until one look came about: a host may not answer, and another pass may be under way.
    /// Not sooner for the holders either: a terminal on its way from the donor is held by nobody for a moment.
    /// </summary>
    private void StartScanTimer() => _scanTimer ??= new Timer(CallbackGuard.ForTimer("look for left terminals", m => ServerLog.Log(m), () =>
    {
        (_scanHost, _scanHolders) = (_hostScanDue, _holderScanDue);
        _ = TakeOverLeftAsync();
    }), null, HostScanDelay, HostScanDelay);

    private void Scanned(bool host)
    {
        lock (_leftLock)
        {
            if (host) _scanHost = _hostScanDue = false;
            else _scanHolders = _holderScanDue = false;
            if (_hostScanDue || _holderScanDue) return;
            _scanTimer?.Dispose();
            _scanTimer = null;
        }
    }

    private void StopHostWatches()
    {
        lock (_leftLock)
        {
            _heldTimer?.Dispose();
            _heldTimer = null;
            _scanTimer?.Dispose();
            _scanTimer = null;
        }
    }

    private abstract record TakeOver(HostSession Session);
    private sealed record Recovered(HostSession Session, CrashNote Note, HostPtyConnection Connection, IReadOnlyList<ReplayPiece> Replay, bool Exited) : TakeOver(Session);
    /// <summary>Cannot be taken over, now or later: its terminal is ended.</summary>
    private sealed record Ended(HostSession Session) : TakeOver(Session);
    /// <summary>Did not answer in time: left running, and tried again (<see cref="TakeOverLeftAsync"/>).</summary>
    private sealed record Left(HostSession Session, string? ProcessId) : TakeOver(Session);

    /// <summary>Test seam: a terminal whose host does not answer for it.</summary>
    internal Func<string, bool>? UnansweredForTests { get; set; }

    private async Task<TakeOver> TakeOverAsync(string place, PtyHostClient client, HostSessionInfo session, CancellationToken ct)
    {
        HostPtyConnection? connection = null;
        string? processId = null;
        try
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(CrashReplayBudget);
            if (await client.ReadNoteAsync(session.Session, step.Token).ConfigureAwait(false) is not { } kept || CrashNote.Read(kept.Note) is not { } note)
            {
                ServerLog.Log($"crash-recovery: host session {session.Session} carries no note this build can read");
                return new Ended(new(place, session.Session));
            }
            processId = note.Process!.Id;
            if (UnansweredForTests?.Invoke(processId) == true) throw new TimeoutException();
            // One whose program has ended is taken over for its exit code and last screen. It gets no new notes, so nothing
            // would ever reset its count: it has none.
            if (session.Exited) note = note with { Attempts = 0 };
            long? skipTo = null;
            var noted = note.Process.Host!.Offset;
            if (note.Attempts >= CrashNote.MaxAttempts)
            {
                // Its saved screen or the output after it may be what takes servers down. The program is neither: it is
                // taken over from here on, with an empty screen until it draws again.
                note = note with
                {
                    Process = note.Process with
                    {
                        Screen = null,
                        Host = note.Process.Host! with { Offset = kept.SentTo },
                        PipeState = note.Process.PipeState is { } was ? WithoutItsReaders(was) : null,
                    },
                };
                skipTo = kept.SentTo;
                ServerLog.Log($"crash-recovery: {note.Attempts} session servers in a row went down soon after taking over {Short(processId)} " +
                    $"(pid {session.Pid}); taking it over without its saved screen");
            }
            var from = note.Process!.Host!.Offset;
            var pipe = note.Process.PipeState;
            if (pipe is not null)
                (pipe, from) = await WithConversationAsync(processId, pipe, noted, kept.SentTo, skipTo, step.Token).ConfigureAwait(false);
            connection = await client.AttachAsync(session.Session, from, session.Pid, step.Token).ConfigureAwait(false);
            // Counted before its state is used: should that be what takes this server down, the next one sees it.
            if (!session.Exited) note = note with { Attempts = note.Attempts + 1 };
            await client.NoteAsync(session.Session, note.Write(), step.Token).ConfigureAwait(false);

            if (pipe is not null)
            {
                // Nothing of a pipe is replayed on the side: what the transcript lacks is read as live output, into the ring and the file.
                return new Recovered(new(place, session.Session), note with { Process = note.Process with { PipeState = pipe } }, connection, [], session.Exited);
            }

            // What the last server had put into its screen is replayed onto the screen here, silently, before anything observes the
            // terminal: its bells and notifications were raised once already. What came after it is read live.
            var replay = new List<ReplayPiece>();
            var output = new MemoryStream();
            long missing = 0;
            var buffer = new byte[ManagedProcess.ReadBufferBytes];
            while (true)
            {
                connection.SkipGap();
                PassWhatIsMissing();
                if (connection.Consumed >= kept.StoredTo) break;
                var want = (int)Math.Min(buffer.Length, kept.StoredTo - connection.Consumed);
                var n = await connection.ReaderStream.ReadAsync(buffer.AsMemory(0, want), step.Token).ConfigureAwait(false);
                PassWhatIsMissing();
                if (n == 0) break;
                output.Write(buffer, 0, n);
            }
            EndPiece();

            // Said by the screen when it gets there: how depends on what it shows by then.
            void PassWhatIsMissing()
            {
                if (connection!.TakeLost() is not (> 0 and var lost)) return;
                EndPiece();
                missing = lost;
            }
            void EndPiece()
            {
                if (output.Length > 0 || missing > 0) replay.Add(new ReplayPiece(missing, output.ToArray()));
                output.SetLength(0);
                missing = 0;
            }
            return new Recovered(new(place, session.Session), note, connection, replay, session.Exited);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or PtyHostRequestException or InvalidDataException)
        {
            // An attach nobody waits for any more may still be carried out: undone either way, or the host goes on saying the
            // terminal is held and no later try takes it.
            if (connection is not null) connection.ReleaseToHost();
            else client.LetGo(session.Session);
            ServerLog.Log($"crash-recovery: host session {session.Session} (pid {session.Pid}) did not answer in time ({ex.GetType().Name}); left running");
            return new Left(new(place, session.Session), processId);
        }
    }

    /// <summary>A chat whose servers keep going down: what their readers held is left out. The conversation is not.</summary>
    private static HandedPipeState WithoutItsReaders(HandedPipeState was) => new()
    {
        Ring = was.Ring,
        LastOutputAt = was.LastOutputAt,
        TurnTrackingRequested = was.TurnTrackingRequested,
        ClaudeInit = was.ClaudeInit is { } init ? init with { Line = null, Overlong = true } : null,
        ClaudeArgv = was.ClaudeArgv,
        ClaudeCwd = was.ClaudeCwd,
        TranscriptBound = was.TranscriptBound,
        Secrets = was.Secrets,
        AtUnknownPlace = true,
    };

    /// <summary>
    /// <paramref name="state"/>, which is exact at <paramref name="noted"/>, with its conversation from the transcript, and
    /// where in the stream to read on: where the transcript ends. Its lines are kept as they are, never read again from the
    /// host, whose output is raw: the last server had replaced the values of secrets this one may not hold. The file and the
    /// note need not agree. Of a file that is ahead, the readers are given the rest; what one that is behind is read
    /// anew, the readers have had (<see cref="HandedPipeState.ReadThrough"/>).
    /// <paramref name="skipTo"/>: what the file lacks before this is left out, and said to be missing.
    /// </summary>
    private async Task<(HandedPipeState State, long From)> WithConversationAsync(string processId, HandedPipeState state, long noted, long sent, long? skipTo, CancellationToken ct)
    {
        if (_transcripts is not { } store) return (state, skipTo ?? noted);
        try
        {
            if (await store.LoadAsync(ManagedProcess.TranscriptKind, processId, ct).ConfigureAwait(false) is not { } kept) return (state, skipTo ?? noted);
            var lines = kept.Lines;
            long from;
            if (PipeStreamMark.End(lines) is { } end && end.Offset <= sent)
            {
                from = end.Offset;
                if (end.Lines < lines.Count)
                {
                    // The start of a chunk whose end was held back as a possible secret: the host sends all of it.
                    lines = [.. lines.Take(end.Lines)];
                    await store.ResetAsync(ManagedProcess.TranscriptKind, processId, kept.Header, lines, ct).ConfigureAwait(false);
                }
            }
            else
            {
                // At most the last moments stand in it twice. Something missing would be worse.
                from = noted;
                ServerLog.Log($"crash-recovery: the transcript of {Short(processId)} does not say where it ends; it is kept whole and continued from its note");
            }

            var behind = PipeStreamMark.Behind(lines, noted);
            var chunks = new List<string>(lines.Count);
            var unread = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                if (i == behind.Line) unread = chunks.Count;
                if (!PipeStreamMark.Is(lines[i]) && System.Buffers.Text.Base64.IsValid(lines[i])) chunks.Add(lines[i]);
            }
            if (behind.Line >= lines.Count) unread = chunks.Count;
            // Numbered back from the last one, whose number clients were given; the file may hold more or fewer than the ring did.
            var counts = state.Ring ?? new RingHandover(0, 0, 0, false, []);
            var next = Math.Max(counts.NextSeq + chunks.Count - unread, chunks.Count);
            var left = skipTo is { } to && to > from ? to - from : 0;
            return (state with
            {
                Ring = counts with { NextSeq = next, HeadTorn = false, Chunks = [.. chunks.Select((c, i) => new RingChunk(next - chunks.Count + i, c))] },
                ReadThrough = from < noted && left == 0 ? noted : 0,
                Unread = !state.AtUnknownPlace && unread < chunks.Count ? unread : null,
                AtUnknownPlace = state.AtUnknownPlace || (from > noted && !behind.Exact),
                LeftOut = left,
            }, from + left);
        }
        // Not a reason to end a chat that runs, nor to show it empty: it is asked for again.
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            throw new IOException($"the transcript could not be read or written: {ex.GetType().Name}", ex);
        }
    }

    /// <summary>The recovered terminals as a handover's package: what <see cref="AdoptHandover"/> takes.</summary>
    private static AdoptionPackage PackageOf(IReadOnlyList<Recovered> taken)
    {
        // The last server's terminals can carry notes from before it (it went before it wrote its own): the longest
        // lineage is the newest server, and every other one named is its ancestor.
        var newest = taken.MaxBy(r => r.Note.Lineage?.Count ?? 0)!.Note;
        var terminals = taken.Where(r => r.Note.Process!.PipeState is null).ToList();
        var pipes = taken.Where(r => r.Note.Process!.PipeState is not null).ToList();
        var manifest = new HandoverManifest
        {
            FormatVersion = HandoverManifest.HostFormat,
            DonorInstanceId = newest.DaemonInstanceId,
            DonorLineage = [.. (newest.Lineage ?? []).Concat(taken.SelectMany(r => (r.Note.Lineage ?? []).Prepend(r.Note.DaemonInstanceId))).Distinct()],
            DonorPid = 0, // gone already: nothing waits for it
            AnswersOnDisk = true,
            Processes = terminals.Select(r => r.Note.Process!).ToList(),
            Pipes = pipes.Count > 0 ? pipes.Select(r => r.Note.Process!).ToList() : null,
            Managers = taken.Select(r => r.Note.Manager).OfType<HandedManager>().DistinctBy(m => m.Id).ToList(),
        };
        return new AdoptionPackage(manifest, [.. terminals.Select(r => r.Connection)], [], [], [.. pipes.Select(r => r.Connection)])
        {
            Replays = [.. terminals.Select(r => r.Replay)],
            Ended = taken.Where(r => r.Exited).Select(r => r.Note.Process!.Id).ToHashSet(StringComparer.Ordinal),
        };
    }

    /// <summary>Test seam: this server stops as a killed process does. Nothing is closed, saved or said; the host keeps its terminals.</summary>
    internal async Task CrashForTestsAsync()
    {
        StopCrashNotesForTests();
        lock (_leftLock) _leftTimer?.Dispose();
        StopHostWatches();
        await ReleaseEndpointAsync().ConfigureAwait(false);
        foreach (var p in _processHandler.LiveProcesses().Where(OnAnotherComputer).ToList())
            await ((HostPtyConnection)p.Connection).Client.DisposeAsync().ConfigureAwait(false);
        await PtyHostRouting.DropConnectionForTestsAsync().ConfigureAwait(false);
    }
}
