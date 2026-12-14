using System.Collections.Concurrent;
using System.Diagnostics;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PtyHost;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Terminals that outlive a session server that CRASHED (docs/design/live-upgrade.md §10.7). Two halves: while it runs,
/// a server leaves a <see cref="CrashNote"/> beside each of its terminals in the PTY host
/// (<see cref="WriteCrashNotesAsync"/>); and a server that starts and finds terminals nobody holds takes over the ones
/// with a note (<see cref="RecoverFromCrashAsync"/>), through the same <see cref="AdoptHandover"/> a live upgrade ends in.
/// A client therefore sees what it sees after an upgrade: the same process ids, a lineage that names the server that
/// went (<see cref="PredecessorInstanceIds"/>), and terminals it reattaches.
/// </summary>
public sealed partial class SessionServer
{
    /// <summary>The whole recovery, at start, before a client is served. The window waits 10 s for a new server's socket.</summary>
    internal static readonly TimeSpan CrashRecoveryBudget = TimeSpan.FromSeconds(6);

    /// <summary>One terminal: attach it and read what its last server had already been sent.</summary>
    internal static readonly TimeSpan CrashReplayBudget = TimeSpan.FromSeconds(4);

    /// <summary>Set by the real daemon (<c>Program</c>): it leaves notes beside its terminals, so they survive its crash.</summary>
    internal bool CrashRecovery { get; set; }

    /// <summary>
    /// It looks for a crashed predecessor's terminals at start. Not for a live upgrade's successor: what it finds unheld
    /// is what its donor is handing it at that moment.
    /// </summary>
    internal bool TakesCrashLeftovers { get; set; }

    private readonly ConcurrentDictionary<string, WrittenNote> _crashNotes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _crashNoteGate = new(1, 1);
    private Timer? _crashNoteTimer;
    private long _servingSince;
    private int _adoptedAttempts;

    /// <summary>The last note written for a terminal: its description without the screen (compared), and that screen with its offset.</summary>
    private sealed record WrittenNote(uint Session, string Facts, string? Screen, long Offset);

    private void StartCrashNotes()
    {
        if (!CrashRecovery || !CrashNotes.Enabled || !PtyHostRouting.Enabled) return;
        _servingSince = Environment.TickCount64;
        _crashNoteTimer ??= new Timer(_ => _ = WriteCrashNotesAsync(), null, CrashNotes.Interval, CrashNotes.Interval);
    }

    /// <summary>One pass over the terminals in the host: writes the note of each whose facts or screen are due. Never throws.</summary>
    internal async Task WriteCrashNotesAsync()
    {
        // A handover in progress (or done) owns the terminals' state; a pass still running is enough.
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _upgrading) == 1 || HandedOver) return;
        if (!await _crashNoteGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var live = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in _processHandler.HandoverCandidates())
            {
                if (p.Connection is not HostPtyConnection { Client: { IsClosed: false } client } host) continue;
                if (!client.Has(BeagleTerm.PtyHost.Protocol.PtyHostProtocol.Features.Note)) return;
                live.Add(p.Id);
                try { await WriteCrashNoteAsync(p, host, client).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or TimeoutException or PtyHostRequestException or OperationCanceledException)
                {
                    if (client.IsClosed) return;
                    ServerLog.Log($"crash-recovery: the note of {Short(p.Id)} was not written: {ex.GetType().Name}");
                }
            }
            foreach (var id in _crashNotes.Keys.Where(id => !live.Contains(id)).ToList()) _crashNotes.TryRemove(id, out _);
        }
        catch (Exception ex) { ServerLog.Log($"crash-recovery: writing notes failed: {ex.GetType().Name}: {ex.Message}"); }
        finally { _crashNoteGate.Release(); }
    }

    private async Task WriteCrashNoteAsync(ManagedProcess p, HostPtyConnection host, PtyHostClient client)
    {
        var manager = ManagersToHand([p.Model.SessionManagerId]).FirstOrDefault();
        // Its runspace is on another machine: nothing here can give the terminal its session back.
        if (manager?.ConnectionKind == nameof(BeagleTerm.Sessions.ConnectionKind.PsRemote)) return;

        _crashNotes.TryGetValue(p.Id, out var last);
        if (last is not null && last.Session != host.Session) last = null;

        var (screen, offset) = (last?.Screen, last?.Offset ?? 0);
        var screenDue = CrashNotes.ScreenDue(last?.Offset, host.Consumed, !Secrets.SecretLeaseCache.Process.Redaction.IsEmpty);
        if (screenDue && p.Pump.CheckpointScreen() is { } now) (screen, offset) = now;
        else if (last is null) return; // a secret's possible start is held back this instant: the next pass

        var stable = Environment.TickCount64 - _servingSince >= CrashNotes.StableAfter.TotalMilliseconds;
        var note = new CrashNote
        {
            DaemonInstanceId = InstanceId,
            Lineage = PredecessorInstanceIds.Count > 0 ? [.. PredecessorInstanceIds] : null,
            Attempts = stable ? 0 : _adoptedAttempts,
            Manager = manager,
            Process = _processHandler.DescribeForHandover(p, -1, -1, screen: null, new HostTerminal(host.PipeName, host.Session, 0)),
        };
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

    /// <summary>When output last arrived changes with every chunk and the next server learns it from the replay: not a reason to write.</summary>
    private static CrashNote WithoutOutputTime(CrashNote note) => note.Process is not { Activity: { } activity } p ? note
        : note with { Process = p with { Activity = activity with { LastOutputAt = null } } };

    /// <summary>
    /// Called once this server owns the socket and before it accepts a client: the terminals the last server left
    /// behind without a word are taken over, and what cannot be is ended as it always was. The socket first, so of two
    /// servers started at once only the one that serves takes them. Never throws, and never longer than
    /// <see cref="CrashRecoveryBudget"/>: a terminal that does not answer in time is left running, unheld, for the next start.
    /// </summary>
    internal async Task RecoverFromCrashAsync()
    {
        using var budget = new CancellationTokenSource(CrashRecoveryBudget);
        try
        {
            if (await PtyHostRouting.ExistingAsync(budget.Token).ConfigureAwait(false) is not { } client) return;
            var unheld = (await client.ListAsync(budget.Token).ConfigureAwait(false)).Where(s => !s.Attached).ToList();
            if (unheld.Count == 0) return;

            var recovered = CrashNotes.Enabled
                ? await Task.WhenAll(unheld.Where(s => s.Noted).Select(s => TakeOverAsync(client, s, budget.Token))).ConfigureAwait(false)
                : [];
            var taken = recovered.OfType<Recovered>().OrderBy(r => r.Note.Process!.StartedAt).ToList();
            var keep = recovered.Where(r => r is not Ended).Select(r => r.Session).ToHashSet();
            foreach (var orphan in unheld.Where(s => !keep.Contains(s.Session)))
            {
                ServerLog.Log($"crash-recovery: ending terminal pid {orphan.Pid} (host session {orphan.Session}): no session server holds it and it cannot be taken over");
                client.SendControl(new System.Text.Json.Nodes.JsonObject { ["op"] = "close", ["session"] = orphan.Session });
            }
            if (taken.Count == 0) return;

            _adoptedAttempts = taken.Max(r => r.Note.Attempts);
            using var package = PackageOf(taken);
            AdoptHandover(package);
            ServerLog.Log($"crash-recovery: session server {Short(package.Manifest.DonorInstanceId)} ended without a word; took over {taken.Count} terminal(s) it had running");
        }
        catch (Exception ex) { ServerLog.Log($"crash-recovery: failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    private abstract record TakeOver(uint Session);
    private sealed record Recovered(uint Session, CrashNote Note, HostPtyConnection Connection, byte[] Replay) : TakeOver(Session);
    /// <summary>Cannot be taken over, now or later: its terminal is ended.</summary>
    private sealed record Ended(uint Session) : TakeOver(Session);
    /// <summary>Did not answer in time, or three servers in a row went down with it: left running, for the next start.</summary>
    private sealed record Left(uint Session) : TakeOver(Session);

    private static async Task<TakeOver> TakeOverAsync(PtyHostClient client, HostSessionInfo session, CancellationToken ct)
    {
        HostPtyConnection? connection = null;
        try
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(CrashReplayBudget);
            if (await client.ReadNoteAsync(session.Session, step.Token).ConfigureAwait(false) is not { } kept || CrashNote.Read(kept.Note) is not { } note)
            {
                ServerLog.Log($"crash-recovery: host session {session.Session} carries no note this build can read");
                return new Ended(session.Session);
            }
            var from = note.Process!.Host!.Offset;
            connection = await client.AttachAsync(session.Session, from, session.Pid, step.Token).ConfigureAwait(false);
            if (note.Attempts >= CrashNote.MaxAttempts)
            {
                await client.NoteAsync(session.Session, (note with { Attempts = 0 }).Write(), step.Token).ConfigureAwait(false);
                connection.ReleaseToHost();
                ServerLog.Log($"crash-recovery: {note.Attempts} session servers in a row went down soon after taking over {Short(note.Process.Id)} " +
                    $"(pid {session.Pid}); left running without one this time, and offered to the next that starts");
                return new Left(session.Session);
            }
            // Counted before its state is used: should that be what takes this server down, the next one sees it.
            note = note with { Attempts = note.Attempts + 1 };
            await client.NoteAsync(session.Session, note.Write(), step.Token).ConfigureAwait(false);

            // What the last server had been sent is replayed onto the screen here, silently, before anything observes the
            // terminal: its bells and notifications were raised once already. What came after it is read live.
            var replay = new MemoryStream();
            var buffer = new byte[ManagedProcess.ReadBufferBytes];
            while (connection.Consumed < kept.SentTo)
            {
                var want = (int)Math.Min(buffer.Length, kept.SentTo - connection.Consumed);
                var n = await connection.ReaderStream.ReadAsync(buffer.AsMemory(0, want), step.Token).ConfigureAwait(false);
                if (n == 0) break;
                replay.Write(buffer, 0, n);
            }
            return new Recovered(session.Session, note, connection, replay.ToArray());
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or PtyHostRequestException or InvalidDataException)
        {
            connection?.ReleaseToHost();
            ServerLog.Log($"crash-recovery: host session {session.Session} (pid {session.Pid}) did not answer in time ({ex.GetType().Name}); left running");
            return new Left(session.Session);
        }
    }

    /// <summary>The recovered terminals as a handover's package: what <see cref="AdoptHandover"/> takes.</summary>
    private static AdoptionPackage PackageOf(IReadOnlyList<Recovered> taken)
    {
        // The last server's terminals can carry notes from before it (it went before it wrote its own): the longest
        // lineage is the newest server, and every other one named is its ancestor.
        var newest = taken.MaxBy(r => r.Note.Lineage?.Count ?? 0)!.Note;
        var manifest = new HandoverManifest
        {
            FormatVersion = HandoverManifest.HostFormat,
            DonorInstanceId = newest.DaemonInstanceId,
            DonorLineage = [.. (newest.Lineage ?? []).Concat(taken.SelectMany(r => (r.Note.Lineage ?? []).Prepend(r.Note.DaemonInstanceId))).Distinct()],
            DonorPid = 0, // gone already: nothing waits for it
            Processes = taken.Select(r => r.Note.Process!).ToList(),
            Managers = taken.Select(r => r.Note.Manager).OfType<HandedManager>().DistinctBy(m => m.Id).ToList(),
        };
        return new AdoptionPackage(manifest, [.. taken.Select(r => r.Connection)], [], [])
        {
            Replays = [.. taken.Select(r => r.Replay)],
        };
    }

    /// <summary>Test seam: this server stops as a killed process does. Nothing is closed, saved or said; the host keeps its terminals.</summary>
    internal async Task CrashForTestsAsync()
    {
        _crashNoteTimer?.Dispose();
        await ReleaseEndpointAsync().ConfigureAwait(false);
        await PtyHostRouting.DropConnectionForTestsAsync().ConfigureAwait(false);
    }
}
