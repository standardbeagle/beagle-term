using BeagleTerm.Lifetimes;
using BeagleTerm.Pty.Transport;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Sessions;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>Terminals on the other computer of a PowerShell remoting session (docs/features/remote-terminals.md).</summary>
internal sealed partial class SessionManagerInstance
{
    /// <summary>
    /// Starts a program in a terminal on the computer this session is connected to. Its own way, not a case of
    /// <see cref="SpawnProcessAsync"/>: nothing of this computer goes along (no environment, secret, token or path), and whatever
    /// fails, nothing is started here. Refused: <see cref="RemoteTerminalRefusedException"/> or <see cref="PsRemoteException"/>, in
    /// words for the user.
    /// </summary>
    /// <param name="command">Null for the shell of the endpoint.</param>
    /// <param name="folder">A folder over there; null for the one this session is in.</param>
    /// <param name="mayCompile">The user said yes, for that computer, to <see cref="RemoteTerminalRefusedException.CompileNotAgreed"/>.</param>
    public async Task<ManagedProcess> StartRemoteTerminalAsync(string? command, string[]? args, string? folder, int cols, int rows,
        bool mayCompile, string processId, Action<string, string, int>? onExited, CancellationToken ct)
    {
        var remote = _remote ?? throw new InvalidOperationException("Not a remote session");
        RefuseWhileWaiting();
        if (remote.TerminalBlock is { } block)
            throw new RemoteTerminalRefusedException(block.Obstacle.ToString(),
                PsRemoteTerminalPolicy.RefusalFor(command, remote.Config.HostLabel, explicitTerminal: true, block)!);

        // Counted as SpawnProcessAsync counts its starts, so the stop rule sees it.
        lock (_processAdmission)
        {
            ThrowIfStopping();
            _spawnsInFlight++;
        }
        PtyHostClient? holder = null;
        try
        {
            // Without the process gate: it may take a minute and a half, and a stop needs the gate.
            (holder, var info) = await remote.OpenHolderAsync(mayCompile, ct).ConfigureAwait(false);
            var program = command ?? ShellOf(info);
            await _processGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await StartInHolderAsync(holder, program, args ?? [], folder ?? FolderThere(remote), cols, rows, processId, onExited, ct).ConfigureAwait(false); }
            finally { _processGate.Release(); }
        }
        finally
        {
            // Closed with its last terminal; when none came of it, after the end of one that starts too late.
            holder?.LeaveWhenAnswered();
            lock (_processAdmission) _spawnsInFlight--;
        }
    }

    private async Task<ManagedProcess> StartInHolderAsync(PtyHostClient holder, string program, string[] args, string? folder, int cols, int rows,
        string processId, Action<string, string, int>? onExited, CancellationToken ct)
    {
        lock (_processAdmission) ThrowIfStopping();
        RecordTerminal(processId, null, folder: null);
        IPtyConnection connection;
        try
        {
            connection = await holder.SpawnAsync(new PtyOptions
            {
                App = program, CommandLine = args, Cwd = folder ?? "", Cols = cols, Rows = rows,
                Name = $"beagle-process-{processId[..Math.Min(8, processId.Length)]}", Environment = new Dictionary<string, string>(),
            }, ct, ownEnvironment: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // One that may have started keeps its record.
            if (ex is PtyHostSpawnUnsureException) Lifetimes?.NoteUnsure(Thing.Terminal(processId));
            else Lifetimes?.Forget(Thing.Terminal(processId));
            if (ex is PtyHostRequestException { Reason: { } reason }) throw new RemoteTerminalRefusedException(reason, ex.Message);
            throw;
        }

        return PublishRemote(connection, program, args, cols, rows, processId, onExited);
    }

    /// <summary>Makes a terminal on another computer one of this session's. The caller holds the process gate.</summary>
    private ManagedProcess PublishRemote(IPtyConnection connection, string program, string[] args, int cols, int rows,
        string processId, Action<string, string, int>? onExited)
    {
        _unpublishedConnections.Add(connection);
        var managed = new ManagedProcess(new ProcessModel
        {
            Id = processId, SessionManagerId = Id,
            Pid = null, // its number over there names something else here
            Kind = ProcessKind.Pty, Command = program, Args = args,
            Name = program[(program.LastIndexOfAny(['\\', '/']) + 1)..], // a path of the other computer
            Cols = cols, Rows = rows, StartedAt = DateTime.UtcNow,
        }, connection, onExited);
        _unpublishedProcesses.Add(managed);
        _unpublishedConnections.Remove(connection);
        try
        {
            lock (_processAdmission)
            {
                ThrowIfStopping();
                if (!_processes.TryAdd(processId, managed)) throw new InvalidOperationException("Failed to register process");
                _unpublishedProcesses.Remove(managed);
            }
            return managed;
        }
        catch
        {
            // Closing it is enough: its holder goes on asking the other computer to end it, also when that is silent now.
            managed.Dispose();
            _unpublishedProcesses.Remove(managed);
            throw;
        }
    }

    /// <summary>
    /// A line for the other computer gets a terminal there when it is one program that needs one, and one is possible. Every other
    /// runs in the session, which refuses what it can't run in words that say why (<see cref="ExecuteAsync"/>).
    /// </summary>
    private static CommandAliasResolver.PtyRoutingDecision RouteThere(PsRemote.PsRemoteChannel remote, string command) =>
        !remote.IsWaiting && remote.TerminalBlock is null && PsRemoteTerminalPolicy.TerminalArgvFor(command) is { } argv
            ? new(true, null, argv) : new(false, null);

    /// <summary>The caller holds <see cref="_processAdmission"/>.</summary>
    private void ThrowIfStopping()
    {
        if (_stopping || Volatile.Read(ref _disposed) != 0) throw new InvalidOperationException(StoppingMessage);
    }

    /// <summary>The endpoint's own PowerShell.</summary>
    private static string ShellOf(RemoteTargetInfo info) => WsmanTarget.WritesFiles(info.PsVersion) ? "powershell.exe" : "pwsh.exe";

    /// <summary>Where the session is over there, when that is a folder on a drive: it may be in the registry, or not known.</summary>
    private static string? FolderThere(PsRemote.PsRemoteChannel remote) =>
        remote.Host.GetCurrentDirectory() is [var drive, ':', '\\', ..] folder && char.IsAsciiLetter(drive) ? folder : null;
}
