using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App;

/// <summary>
/// Lightweight GUI-side PowerShell runspace for a desktop.
/// Provides $window and $p proxy variables and routes command bar input:
///   - Starts with '/' -> slash command (local dispatch)
///   - sm:resolve-command says TUI -> process:spawn on session manager
///   - Otherwise -> sm:exec on session manager
/// Does NOT execute user commands (the session manager's runspace does that).
/// </summary>
internal sealed class DesktopControlPlane : IDisposable
{
    private readonly string _desktopId;
    private readonly MessageSender _sender;
    private readonly ISessionBridgeManager _bridgeManager;
    private readonly Runspace _runspace;
    private readonly WindowProxy _window;
    private bool _disposed;

    public DesktopControlPlane(
        string desktopId,
        MessageSender sender,
        ISessionBridgeManager bridgeManager,
        string? sessionManagerId = null)
    {
        _desktopId = desktopId;
        _sender = sender;
        _bridgeManager = bridgeManager;

        _window = new WindowProxy(desktopId, sender, sessionManagerId);

        _runspace = RunspaceFactory.CreateRunspace();
        _runspace.Open();
        _runspace.SessionStateProxy.SetVariable("window", _window);
        _runspace.SessionStateProxy.SetVariable("p", _window.Foreground);
    }

    /// <summary>The $window proxy for this desktop.</summary>
    public WindowProxy Window => _window;

    /// <summary>The desktop ID this control plane belongs to.</summary>
    public string DesktopId => _desktopId;

    /// <summary>Whether the underlying PS runspace is open and usable.</summary>
    public bool IsRunspaceOpen => !_disposed && _runspace.RunspaceStateInfo.State == RunspaceState.Opened;

    /// <summary>
    /// Updates the $p variable to point to the current foreground process.
    /// Call when the foreground process changes.
    /// </summary>
    public void UpdateForegroundProxy()
    {
        if (_disposed) return;
        _runspace.SessionStateProxy.SetVariable("p", _window.Foreground);
    }

    /// <summary>
    /// Route a command bar input to the appropriate handler.
    /// Returns a <see cref="CommandRoute"/> describing what was dispatched.
    /// </summary>
    public async Task<CommandRoute> RouteCommandAsync(string input)
    {
        var trimmed = input.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new CommandRoute(CommandRouteKind.Empty, trimmed);

        // Slash commands are dispatched locally
        if (trimmed.StartsWith('/'))
            return RouteSlashCommand(trimmed);

        // Try resolve-command via bridge to determine TUI vs job
        var resolveResult = await TryResolveCommandAsync(trimmed);
        if (resolveResult is not null && resolveResult.Value.IsTui)
        {
            _sender.Send("process:spawn", new
            {
                desktopId = _desktopId,
                command = resolveResult.Value.Command,
                args = resolveResult.Value.Args,
                sessionManagerId = _window.SessionManagerId
            });
            return new CommandRoute(CommandRouteKind.ProcessSpawn, trimmed);
        }

        // Default: send as sm:exec
        _sender.Send("sm:exec", new
        {
            command = trimmed,
            desktopId = _desktopId,
            sessionManagerId = _window.SessionManagerId
        });
        return new CommandRoute(CommandRouteKind.SmExec, trimmed);
    }

    private CommandRoute RouteSlashCommand(string input)
    {
        var spaceIdx = input.IndexOf(' ');
        var name = spaceIdx >= 0 ? input[1..spaceIdx] : input[1..];
        var args = spaceIdx >= 0 ? input[(spaceIdx + 1)..].Trim() : string.Empty;

        switch (name.ToLowerInvariant())
        {
            case "x":
                // Force PTY spawn: /x <command> [args]
                var xParts = args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var xCommand = xParts.Length > 0 ? xParts[0] : string.Empty;
                var xArgs = xParts.Length > 1 ? xParts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
                _sender.Send("process:spawn", new
                {
                    desktopId = _desktopId,
                    command = xCommand,
                    args = xArgs,
                    sessionManagerId = _window.SessionManagerId
                });
                return new CommandRoute(CommandRouteKind.ProcessSpawn, input);

            case "view":
                _sender.Send("view:open", new
                {
                    desktopId = _desktopId,
                    path = args
                });
                return new CommandRoute(CommandRouteKind.LocalDispatch, input);

            case "edit":
                _sender.Send("view:edit", new
                {
                    desktopId = _desktopId,
                    path = args
                });
                return new CommandRoute(CommandRouteKind.LocalDispatch, input);

            default:
                _sender.Send("slash:unknown", new
                {
                    desktopId = _desktopId,
                    name,
                    args
                });
                return new CommandRoute(CommandRouteKind.LocalDispatch, input);
        }
    }

    private async Task<ResolveResult?> TryResolveCommandAsync(string input)
    {
        try
        {
            var bridge = await _bridgeManager.GetOrCreateBridgeAsync(
                new LocalTransportConfig());

            var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            var command = parts[0];

            var response = await bridge.SendRequestAsync("sm.resolveCommand", new
            {
                command,
                sessionManagerId = _window.SessionManagerId
            });

            if (response.IsError || response.Result is not { } result)
                return null;

            var isTui = result.TryGetProperty("isTui", out var tuiEl) && tuiEl.GetBoolean();
            var resolvedArgs = parts.Length > 1
                ? parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();

            return new ResolveResult(command, resolvedArgs, isTui);
        }
        catch
        {
            // If resolve fails, caller will default to sm:exec
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runspace.Close();
        _runspace.Dispose();
    }

    private readonly record struct ResolveResult(string Command, string[] Args, bool IsTui);
}

/// <summary>Describes how a command was routed by the control plane.</summary>
internal enum CommandRouteKind
{
    Empty,
    SmExec,
    ProcessSpawn,
    LocalDispatch
}

/// <summary>Result of command routing.</summary>
internal readonly record struct CommandRoute(CommandRouteKind Kind, string Input);

/// <summary>
/// Proxy object exposed as $window in the desktop PS runspace.
/// Provides access to desktop processes, foreground process, and session manager.
/// Method calls translate to messages sent via the transport.
/// </summary>
public sealed class WindowProxy
{
    private readonly string _desktopId;
    private readonly MessageSender _sender;
    private readonly List<ProcessProxy> _processes = new();
    private ProcessProxy? _foreground;
    private string? _sessionManagerId;

    internal WindowProxy(string desktopId, MessageSender sender, string? sessionManagerId)
    {
        _desktopId = desktopId;
        _sender = sender;
        _sessionManagerId = sessionManagerId;
    }

    /// <summary>The desktop ID this window represents.</summary>
    public string DesktopId => _desktopId;

    /// <summary>List of process proxies in this desktop.</summary>
    public IReadOnlyList<ProcessProxy> Processes => _processes;

    /// <summary>The foreground process proxy, or null if none.</summary>
    public ProcessProxy? Foreground => _foreground;

    /// <summary>Proxy to the session manager for this desktop.</summary>
    public SessionManagerProxy? SessionManager =>
        _sessionManagerId is not null
            ? new SessionManagerProxy(_sessionManagerId, _sender)
            : null;

    /// <summary>The session manager ID, if connected.</summary>
    public string? SessionManagerId
    {
        get => _sessionManagerId;
        internal set => _sessionManagerId = value;
    }

    /// <summary>Add a process proxy to this desktop's process list.</summary>
    internal void AddProcess(ProcessProxy process)
    {
        _processes.Add(process);
    }

    /// <summary>Remove a process proxy from this desktop.</summary>
    internal bool RemoveProcess(string processId)
    {
        var idx = _processes.FindIndex(p => p.ProcessId == processId);
        if (idx < 0) return false;
        if (_foreground?.ProcessId == processId) _foreground = null;
        _processes.RemoveAt(idx);
        return true;
    }

    /// <summary>Set the foreground process by ID.</summary>
    internal void SetForeground(string? processId)
    {
        _foreground = processId is not null
            ? _processes.Find(p => p.ProcessId == processId)
            : null;
    }
}

/// <summary>
/// Proxy object exposed as $p (or $window.Foreground) in the desktop PS runspace.
/// Method calls send process:* messages through the transport.
/// </summary>
public sealed class ProcessProxy
{
    private readonly string _processId;
    private readonly MessageSender _sender;

    internal ProcessProxy(string processId, MessageSender sender)
    {
        _processId = processId;
        _sender = sender;
    }

    /// <summary>The process ID this proxy represents.</summary>
    public string ProcessId => _processId;

    /// <summary>Send process:resize message.</summary>
    public void Resize(int cols, int rows)
    {
        _sender.Send("process:resize", new { processId = _processId, cols, rows });
    }

    /// <summary>Send process:background message.</summary>
    public void Background()
    {
        _sender.Send("process:background", new { processId = _processId });
    }

    /// <summary>Send process:kill message.</summary>
    public void Kill()
    {
        _sender.Send("process:kill", new { processId = _processId });
    }

    /// <summary>Send process:foreground message.</summary>
    public void Foreground()
    {
        _sender.Send("process:foreground", new { processId = _processId });
    }

    /// <summary>Send process:input message.</summary>
    public void SendInput(string data)
    {
        _sender.Send("process:input", new { processId = _processId, data });
    }
}

/// <summary>
/// Proxy object exposed as $window.SessionManager in the desktop PS runspace.
/// Provides access to session manager operations via message transport.
/// </summary>
public sealed class SessionManagerProxy
{
    private readonly string _sessionManagerId;
    private readonly MessageSender _sender;

    internal SessionManagerProxy(string sessionManagerId, MessageSender sender)
    {
        _sessionManagerId = sessionManagerId;
        _sender = sender;
    }

    /// <summary>The session manager ID.</summary>
    public string SessionManagerId => _sessionManagerId;

    /// <summary>Send sm:exec message.</summary>
    public void Exec(string command)
    {
        _sender.Send("sm:exec", new { command, sessionManagerId = _sessionManagerId });
    }

    /// <summary>Send sm:cancel message.</summary>
    public void Cancel(string? executionId = null)
    {
        _sender.Send("sm:cancel", new { sessionManagerId = _sessionManagerId, executionId });
    }
}
