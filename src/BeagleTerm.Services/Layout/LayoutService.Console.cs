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
                : $"[LayoutService] desktop {desktopId}: process {id} is not its CLI (another console is); it stays as an extra shell");
    }

    /// <summary>Brings one desktop's in-memory <c>IsCli</c> flags into line with <see cref="CliRoles"/>.</summary>
    private static void ApplyCliMarksLocked(DesktopEntry d)
    {
        var assignment = CliRoles.Assign(d.Processes);
        for (var i = 0; i < d.Processes.Count; i++)
            if (assignment.Mark.TryGetValue(d.Processes[i].Id, out var value))
                d.Processes[i] = d.Processes[i] with { IsCli = value };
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
    /// Folds an extra shell into the CLI as its shell for that machine (same session, nothing restarts). Refused
    /// when the CLI already has a shell on that machine — the CLI holds one per machine.
    /// </summary>
    public (string DesktopId, ConsoleHost Host, ConsoleSettings Settings) FoldIntoCli(string extraShellId, string homeHostKey, string hostKey)
    {
        lock (_lock)
        {
            Load();
            var d = _desktops.FirstOrDefault(x => x.Processes.Any(p => p.Id == extraShellId))
                ?? throw new ConsoleOpException("Unknown shell", "unknown-shell");
            var cliId = CliRoles.Assign(d.Processes).CliId;
            var extra = d.Processes.First(p => p.Id == extraShellId);
            if (cliId is null || CliRoles.RoleOf(extra, cliId) != CliRoles.ExtraShell)
                throw new ConsoleOpException("That shell is not an extra shell", "not-extra-shell");
            var i = d.Processes.FindIndex(p => p.Id == cliId);
            var settings = EnsureSettings(d.Processes[i], homeHostKey, null);
            if (settings.Open(hostKey, homeHostKey) is not null)
                throw new ConsoleOpException("The CLI already has a shell on that machine", "machine-taken");
            if (settings.Hosts.Count >= ConsoleSettings.MaxHosts)
                throw new ConsoleOpException("This CLI has too many machines", "too-many-machines");

            var host = new ConsoleHost(hostKey, settings.Hosts.Max(h => h.Number) + 1, extraShellId);
            var next = settings with { Hosts = [.. settings.Hosts, host] };
            var before = CaptureLocked();
            d.Processes[i] = d.Processes[i] with { Console = next };
            var j = d.Processes.FindIndex(p => p.Id == extraShellId);
            d.Processes[j] = d.Processes[j] with { ConsoleOf = cliId, IsCli = false };
            try { PersistLocked(d.Id); }
            catch { RestoreLocked(before); throw; }
            return (d.Id, host, next);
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
