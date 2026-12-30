using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>Why a console op was refused: fixed, client-safe text plus a reason word the window switches on.</summary>
public sealed class ConsoleOpException(string message, string reason) : Exception(message)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The CLI's own state (docs/features/cli.md): which row is the CLI, its machines with their sticky numbers, its
/// target and shell, the accepted-command order, and where moved items went. The desktop owner's daemon holds all of
/// it; a window sends facts (this console, this machine, this text) and renders what comes back.
/// </summary>
public sealed partial class LayoutService
{
    /// <summary>The longest command line accepted: a bound on the stored row, not a product limit.</summary>
    public const int MaxConsoleCommandChars = 64 * 1024;

    /// <summary>
    /// Persists the CLI marks <see cref="CliRoles"/> decides for every desktop, in memory and in the store. This is
    /// the once-per-desktop migration: a desktop with no marked row gets its first console marked, and a desktop
    /// with two marked rows keeps the earlier one. A failed write is logged and leaves the rows as stored; the next
    /// load decides the same and tries again.
    /// </summary>
    private void AssignClisLocked()
    {
        List<(string Id, bool Value, string DesktopId)>? writes = null;
        foreach (var d in _desktops)
        {
            var assignment = CliRoles.Assign(d.Processes);
            foreach (var (id, value) in assignment.Mark)
                (writes ??= []).Add((id, value, d.Id));
        }
        if (writes is null) return;
        try
        {
            _store.InTransaction(() =>
            {
                foreach (var (id, value, _) in writes) _store.SetProcessIsCli(id, value);
            });
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[LayoutService] CLI assignment write failed: {ex.GetType().Name}");
            return;
        }
        foreach (var d in _desktops) ApplyCliMarksLocked(d);
        foreach (var (id, value, desktopId) in writes)
            _log?.Invoke(value
                ? $"[LayoutService] desktop {desktopId}: process {id} is its CLI"
                : $"[LayoutService] desktop {desktopId}: process {id} is not its CLI (another console is)");
    }

    /// <summary>Brings one desktop's in-memory <c>IsCli</c> flags into line with <see cref="CliRoles"/>.</summary>
    private static void ApplyCliMarksLocked(DesktopEntry d)
    {
        var assignment = CliRoles.Assign(d.Processes);
        for (var i = 0; i < d.Processes.Count; i++)
            if (assignment.Mark.TryGetValue(d.Processes[i].Id, out var value))
                d.Processes[i] = d.Processes[i] with { IsCli = value };
    }

    /// <summary>
    /// Carries every other shell of a desktop into its CLI, in memory: the row and its session stay, it becomes a
    /// machine shell, and the CLI holds its machine. A machine the CLI already has a shell on keeps that shell, and the
    /// carried one is a <b>spare</b>: its row stays under a closed machine entry, so what runs in it stays reachable
    /// until a window has merged it and says so (<see cref="ForgetSpareShell"/>). Answers the consoles whose queue and
    /// moves belong to the CLI now, or null when there was nothing to carry.
    /// </summary>
    private static List<string>? CarryShellsLocked(DesktopEntry d)
    {
        if (CliRoles.Assign(d.Processes).CliId is not { } cliId) return null;
        List<string>? carried = null;
        // The machines as consoles that are no longer the CLI held them: the window knew their keys, a URI is only a guess.
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var j = 0; j < d.Processes.Count; j++)
        {
            var p = d.Processes[j];
            if (p.Id == cliId || p.Type != CliRoles.ConsoleType || p.ConsoleOf == cliId) continue;
            foreach (var h in p.Console?.Hosts ?? []) known[h.ProcessId ?? p.Id] = h.HostKey;
            (carried ??= []).Add(p.Id);
        }
        if (carried is null) return null;

        var i = d.Processes.FindIndex(p => p.Id == cliId);
        var settings = d.Processes[i].Console is { Hosts.Count: > 0 } s ? s
            // No shell yet: the first window to open the console says its old choice (EnsureConsole).
            : new ConsoleSettings([new ConsoleHost(CliRoles.HostKeyOf(d.Processes[i]), 1)], CliRoles.HostKeyOf(d.Processes[i]),
                d.Processes[i].Console?.Shell);
        foreach (var id in carried)
        {
            var j = d.Processes.FindIndex(p => p.Id == id);
            var key = known.GetValueOrDefault(id) ?? CliRoles.HostKeyOf(d.Processes[j]);
            var taken = settings.Open(key, CliRoles.HostKeyOf(d.Processes[i])) is not null;
            settings = settings with
            {
                Hosts = [.. settings.Hosts, new ConsoleHost(key, settings.Hosts.Max(h => h.Number) + 1, id, Closed: taken)],
            };
            d.Processes[j] = d.Processes[j] with { ConsoleOf = cliId, IsCli = false, IsForeground = false, Console = null };
            if (d.ForegroundProcessId == id) d.ForegroundProcessId = cliId;
        }
        d.Processes[i] = d.Processes[i] with { Console = settings };
        return carried;
    }

    /// <summary>
    /// <see cref="CarryShellsLocked"/> for every desktop as it is loaded: the rows, and a former CLI's accepted
    /// commands and moves, change in one transaction. A failed write is logged and leaves the rows as stored; the next
    /// load carries them again.
    /// </summary>
    private void CarryStoredShellsLocked()
    {
        foreach (var d in _desktops)
        {
            var rows = d.Processes.ToList();
            var foreground = d.ForegroundProcessId;
            if (CarryShellsLocked(d) is not { } carried) continue;
            var cliId = CliRoles.Assign(d.Processes).CliId;
            var cli = d.Processes.First(p => p.Id == cliId);
            try
            {
                _store.InTransaction(() =>
                {
                    foreach (var p in d.Processes.Where(p => p.Id == cli.Id || carried.Contains(p.Id)))
                        _store.UpsertDesktopProcess(p with { DesktopId = d.Id, IsForeground = p.Id == d.ForegroundProcessId });
                    foreach (var id in carried)
                        _store.HandOverConsole(id, cli.Id, key => cli.Console!.Open(key, CliRoles.HostKeyOf(cli))?.HostKey ?? key, DateTime.UtcNow);
                });
            }
            catch (Exception ex)
            {
                d.Processes.Clear();
                d.Processes.AddRange(rows);
                d.ForegroundProcessId = foreground;
                _log?.Invoke($"[LayoutService] desktop {d.Id}: carrying its other shells into its CLI failed: {ex.GetType().Name}");
                continue;
            }
            foreach (var id in carried)
                _log?.Invoke($"[LayoutService] desktop {d.Id}: shell {id} is now its CLI's"
                    + (cli.Console!.Hosts.Any(h => h.ProcessId == id && h.Closed) ? " (a spare: the CLI has a shell on that machine)" : ""));
        }
    }

    /// <summary>
    /// A console's shells stay on their desktop (docs/features/cli.md, Decision 7): closing the CLI is closing the
    /// desktop, and a machine shell is part of it.
    /// </summary>
    private static void RefuseShellMove(DesktopEntry from, string processId)
    {
        if (CliRoles.Assign(from.Processes).CliId == processId)
            throw new ConsoleOpException("The desktop's console cannot be moved", "cli-not-movable");
        if (from.Processes.Any(p => p.Id == processId && !string.IsNullOrEmpty(p.ConsoleOf)))
            throw new ConsoleOpException("A machine of the desktop's console cannot be moved", "machine-shell-not-movable");
    }

    /// <summary>
    /// The CLI without the machine whose shell row is gone, in memory: the machine is closed as
    /// <see cref="CloseMachineShell"/> closes it, and a spare's entry goes with it. Answers the machine's key when it
    /// was open, for its waiting commands.
    /// </summary>
    private static (string ConsoleId, string HostKey)? DropShellLocked(DesktopEntry d, DesktopProcess removed)
    {
        var i = d.Processes.FindIndex(p => p.Id == removed.ConsoleOf);
        if (i < 0 || d.Processes[i].Console is not { } settings) return null;
        if (settings.Hosts.FirstOrDefault(h => h.ProcessId == removed.Id) is not { } host) return null;
        d.Processes[i] = d.Processes[i] with
        {
            Console = host.Closed
                ? settings with { Hosts = settings.Hosts.Where(h => h != host).ToList() }
                : settings with
                {
                    Hosts = settings.Hosts.Select(h => h == host ? h with { Closed = true } : h).ToList(),
                    Target = settings.Target == host.HostKey ? settings.Hosts.First(h => h.ProcessId is null).HostKey : settings.Target,
                },
        };
        return host.Closed ? null : (removed.ConsoleOf!, host.HostKey);
    }

    /// <summary>
    /// Forgets a spare (<see cref="CarryShellsLocked"/>) once its session has ended, by name. Refused for any other shell;
    /// a spare already forgotten answers null.
    /// </summary>
    public (string DesktopId, DesktopProcess? Removed, ConsoleSettings? Settings) ForgetSpareShell(string consoleId, string processId)
    {
        lock (_lock)
        {
            Load();
            var (d, i) = CliLocked(consoleId);
            if (d.Processes.FirstOrDefault(p => p.Id == processId) is not { } spare) return (d.Id, null, d.Processes[i].Console);
            if (spare.ConsoleOf != consoleId || d.Processes[i].Console?.Hosts.Any(h => h.ProcessId == processId && h.Closed) != true)
                throw new ConsoleOpException("That shell is not a spare", "not-spare");
            RemoveProcess(processId);
            return (d.Id, spare, _desktops.First(x => x.Id == d.Id).Processes.First(p => p.Id == consoleId).Console);
        }
    }

    private (DesktopEntry Desktop, int Index) CliLocked(string consoleId)
    {
        foreach (var d in _desktops)
        {
            var i = d.Processes.FindIndex(p => p.Id == consoleId);
            if (i < 0) continue;
            if (CliRoles.Assign(d.Processes).CliId != consoleId)
                throw new ConsoleOpException("That process is not its desktop's CLI", "not-cli");
            return (d, i);
        }
        throw new ConsoleOpException("Unknown console", "unknown-console");
    }

    /// <summary>The CLI's settings, made on first use with its home machine as number 1 and its target.</summary>
    private static ConsoleSettings EnsureSettings(DesktopProcess cli, string homeHostKey, string? shell) =>
        cli.Console is { Hosts.Count: > 0 } s
            ? s
            : new ConsoleSettings([new ConsoleHost(homeHostKey, 1)], homeHostKey,
                ConsoleSettings.IsShell(shell) ? shell : cli.Console?.Shell ?? ConsoleSettings.PsBash);

    private void WriteCliLocked(DesktopEntry d, int index, ConsoleSettings settings)
    {
        d.Processes[index] = d.Processes[index] with { Console = settings };
        PersistLocked(d.Id);
    }

    /// <summary>
    /// The CLI's settings after making sure they exist (<paramref name="homeHostKey"/> seeds them, with
    /// <paramref name="shell"/> as the shell — the window's old per-desktop choice on upgrade).
    /// </summary>
    public (string DesktopId, ConsoleSettings Settings) EnsureConsole(string consoleId, string homeHostKey, string? shell = null)
    {
        lock (_lock)
        {
            Load();
            var (d, i) = CliLocked(consoleId);
            var settings = EnsureSettings(d.Processes[i], homeHostKey, shell);
            // Settings a carry-over made have no shell: the first window to ask settles it, with its old choice if it has one.
            if (settings.Shell is null)
                settings = settings with { Shell = ConsoleSettings.IsShell(shell) ? shell : ConsoleSettings.PsBash };
            if (!ReferenceEquals(settings, d.Processes[i].Console)) WriteCliLocked(d, i, settings);
            return (d.Id, settings);
        }
    }

    /// <summary>
    /// Adds a machine shell to the CLI: <paramref name="shell"/> becomes a process row marked <c>console_of</c>,
    /// and the machine gets the next sticky number. Idempotent per machine — the CLI holds one shell per machine — so
    /// two quick adds (two Enters while a machine connects) answer the same shell. The home machine answers the CLI
    /// itself. Returns the machine, whether this call made it, and the desktop.
    /// </summary>
    public (string DesktopId, ConsoleHost Host, bool Created, ConsoleSettings Settings) AddMachineShell(
        string consoleId, string homeHostKey, string hostKey, DesktopProcess shell, bool target = true)
    {
        lock (_lock)
        {
            Load();
            var (d, i) = CliLocked(consoleId);
            var settings = EnsureSettings(d.Processes[i], homeHostKey, null);
            if (settings.Open(hostKey, homeHostKey) is { } open)
            {
                var retargeted = target && settings.Target != open.HostKey ? settings with { Target = open.HostKey } : settings;
                if (!ReferenceEquals(retargeted, d.Processes[i].Console)) WriteCliLocked(d, i, retargeted);
                return (d.Id, open, false, retargeted);
            }
            if (settings.Hosts.Count >= ConsoleSettings.MaxHosts)
                throw new ConsoleOpException("This CLI has too many machines", "too-many-machines");
            if (_desktops.Any(x => x.Processes.Any(p => p.Id == shell.Id)))
                throw new ConsoleOpException("That process already exists", "process-exists");

            var host = new ConsoleHost(hostKey, settings.Hosts.Max(h => h.Number) + 1, shell.Id);
            var next = settings with
            {
                Hosts = [.. settings.Hosts, host],
                Target = target ? hostKey : settings.Target,
            };
            var before = CaptureLocked();
            d.Processes[i] = d.Processes[i] with { Console = next };
            d.Processes.Add(shell with
            {
                DesktopId = d.Id, ConsoleOf = consoleId, IsCli = false, IsForeground = false, Type = CliRoles.ConsoleType,
            });
            try { PersistLocked(d.Id); }
            catch { RestoreLocked(before); throw; }
            return (d.Id, host, true, next);
        }
    }

    /// <summary>
    /// Closes one machine's shell in the CLI — the user's own act. The number is retired (it leaves a gap), the
    /// shell row is forgotten, and the machine's waiting commands are cancelled. The home machine cannot be closed:
    /// it is the CLI's own shell. Returns the forgotten row so the window can end its session (a stop is the
    /// window's act on the machine's daemon), and the commands that stopped waiting.
    /// </summary>
    public (string DesktopId, DesktopProcess? Removed, IReadOnlyList<ConsoleQueueEntry> Cancelled, ConsoleSettings Settings)
        CloseMachineShell(string consoleId, string hostKey)
    {
        lock (_lock)
        {
            Load();
            var (d, i) = CliLocked(consoleId);
            var settings = d.Processes[i].Console;
            var open = settings?.Open(hostKey) ?? throw new ConsoleOpException("That machine is not in this CLI", "unknown-machine");
            if (open.ProcessId is null)
                throw new ConsoleOpException("The CLI's own machine cannot be closed; close the desktop instead", "home-machine");

            var home = settings.Hosts.First(h => h.ProcessId is null);
            var next = settings with
            {
                Hosts = settings.Hosts.Select(h => h == open ? h with { Closed = true } : h).ToList(),
                Target = settings.Target == open.HostKey ? home.HostKey : settings.Target,
            };
            var before = CaptureLocked();
            var wasPending = _removedProcessIds.Contains(open.ProcessId);
            var removed = d.Processes.FirstOrDefault(p => p.Id == open.ProcessId);
            d.Processes[i] = d.Processes[i] with { Console = next };
            if (removed is not null)
            {
                d.Processes.Remove(removed);
                _removedProcessIds.Add(removed.Id);
                if (d.ForegroundProcessId == removed.Id) d.ForegroundProcessId = consoleId;
            }
            try { PersistLocked(); }
            catch
            {
                RestoreLocked(before);
                if (!wasPending && removed is not null) _removedProcessIds.Remove(removed.Id);
                throw;
            }
            var cancelled = _store.SettleWaitingConsoleCommands(consoleId, open.HostKey, ConsoleQueueStates.Cancelled,
                "machine-closed", DateTime.UtcNow);
            return (d.Id, removed, cancelled, next);
        }
    }

    /// <summary>
    /// Sets where the CLI's next command runs and in which shell; null keeps either. The machine must be one of the
    /// CLI's open machines.
    /// </summary>
    public (string DesktopId, ConsoleSettings Settings) SetConsoleTarget(string consoleId, string homeHostKey, string? hostKey, string? shell, string? ifTarget = null)
    {
        lock (_lock)
        {
            Load();
            var (d, i) = CliLocked(consoleId);
            var settings = EnsureSettings(d.Processes[i], homeHostKey, shell);
            var open = hostKey is null ? null : settings.Open(hostKey, homeHostKey);
            if (hostKey is not null && open is null)
                throw new ConsoleOpException("That machine is not in this CLI", "unknown-machine");
            if (ifTarget is not null && settings.Target != (settings.Open(ifTarget, homeHostKey)?.HostKey ?? ifTarget))
                throw new ConsoleOpException("The next command already runs on another machine", "target-moved");
            if (shell is not null && !ConsoleSettings.IsShell(shell))
                throw new ConsoleOpException("Unknown shell", "unknown-shell");
            var next = settings with { Target = open?.HostKey ?? settings.Target, Shell = shell ?? settings.Shell };
            if (next != d.Processes[i].Console) WriteCliLocked(d, i, next);
            return (d.Id, next);
        }
    }

    /// <summary>
    /// What an older window asks for a shell it still draws as a second console. The shell is the CLI's already
    /// (<see cref="CarryShellsLocked"/>), so this only answers: its machine, or that the CLI has another shell there.
    /// </summary>
    public (string DesktopId, ConsoleHost Host, ConsoleSettings Settings) FoldIntoCli(string shellId, string homeHostKey, string hostKey)
    {
        lock (_lock)
        {
            Load();
            var d = _desktops.FirstOrDefault(x => x.Processes.Any(p => p.Id == shellId))
                ?? throw new ConsoleOpException("Unknown shell", "unknown-shell");
            var settings = d.Processes.FirstOrDefault(p => p.Id == CliRoles.Assign(d.Processes).CliId)?.Console;
            if (settings?.Hosts.FirstOrDefault(h => h.ProcessId == shellId) is not { } host)
                throw new ConsoleOpException("That shell is not an extra shell", "not-extra-shell");
            if (host.Closed) throw new ConsoleOpException("The CLI already has a shell on that machine", "machine-taken");
            return (d.Id, host, settings);
        }
    }

    /// <summary>
    /// Accepts a command for the CLI: the daemon hands out its place in the one cross-machine order (<c>seq</c>) and
    /// stores it as a waiting row, in one transaction. Idempotent per (console, request): a retry gets the same row.
    /// The machine must be one of the CLI's open machines.
    /// </summary>
    public (string DesktopId, ConsoleQueueEntry Entry, bool Created) AcceptConsoleCommand(string consoleId, string homeHostKey,
        string requestId, string hostKey, string command, string place)
    {
        if (command.Length is 0 or > MaxConsoleCommandChars)
            throw new ConsoleOpException("Invalid command", "invalid-command");
        if (!ConsolePlaces.IsKnown(place)) throw new ConsoleOpException("Invalid place", "invalid-place");
        lock (_lock)
        {
            Load();
            var (d, i) = CliLocked(consoleId);
            var settings = EnsureSettings(d.Processes[i], homeHostKey, null);
            if (!ReferenceEquals(settings, d.Processes[i].Console)) WriteCliLocked(d, i, settings);
            if (settings.Open(hostKey, homeHostKey) is not { } open)
            {
                // A retry of a request accepted before the machine closed still gets its row back.
                if (_store.ReadConsoleQueue(consoleId).FirstOrDefault(e => e.RequestId == requestId) is { } earlier)
                    return (d.Id, earlier, false);
                throw new ConsoleOpException("That machine is not in this CLI", "unknown-machine");
            }
            var accepted = _store.AcceptConsoleCommand(consoleId, requestId, open.HostKey, command, place, DateTime.UtcNow)
                ?? throw new ConsoleOpException("Unknown console", "unknown-console");
            return (d.Id, accepted.Entry, accepted.Created);
        }
    }

    /// <summary>Compare-and-set on an accepted command (see <see cref="ConsoleQueueStates.CanMove"/>).</summary>
    public (string DesktopId, ConsoleQueueEntry Entry, bool Moved) MoveConsoleCommand(string consoleId, string requestId,
        string from, string to, string? executionId, string? reason, TimeSpan? lease = null)
    {
        if (!ConsoleQueueStates.IsKnown(from) || !ConsoleQueueStates.IsKnown(to))
            throw new ConsoleOpException("Invalid state", "invalid-state");
        lock (_lock)
        {
            Load();
            var (d, _) = CliLocked(consoleId);
            var moved = _store.MoveConsoleCommand(consoleId, requestId, from, to, executionId, reason, DateTime.UtcNow, lease)
                ?? throw new ConsoleOpException("Unknown command", "unknown-command");
            return (d.Id, moved.Entry, moved.Moved);
        }
    }

    /// <summary>The CLI's accepted commands in <c>seq</c> order, and its move records.</summary>
    public (string DesktopId, IReadOnlyList<ConsoleQueueEntry> Queue, IReadOnlyList<ConsoleMove> Moves) ReadConsole(string consoleId)
    {
        lock (_lock)
        {
            Load();
            var (d, _) = CliLocked(consoleId);
            return (d.Id, _store.ReadConsoleQueue(consoleId), _store.ReadConsoleMoves(consoleId));
        }
    }

    /// <summary>Records where an item the CLI started was moved (a pane, the dock, another desktop).</summary>
    public (string DesktopId, ConsoleMove Move) RecordConsoleMove(ConsoleMove move)
    {
        lock (_lock)
        {
            Load();
            var (d, _) = CliLocked(move.ConsoleId);
            return (d.Id, _store.PutConsoleMove(move));
        }
    }

    /// <summary>Marks a moved item ended; idempotent. Null when nothing records it.</summary>
    public ConsoleMove? EndConsoleMove(string daemonProcessId, string how) =>
        _store.EndConsoleMove(daemonProcessId, how, DateTime.UtcNow);

    /// <summary>Forgets a move record (Bring back, or the user dismissing an ended stub).</summary>
    public bool ForgetConsoleMove(string daemonProcessId) => _store.ForgetConsoleMove(daemonProcessId);
}
