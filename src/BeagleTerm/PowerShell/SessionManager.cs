using System.Collections.Concurrent;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The GUI process's own PowerShell runspaces — which, in the app, is only the plugin runspace
/// (<see cref="GetOrCreateDefaultSession"/>, built on the first plugin message).
///
/// <para>
/// Tabs do not get one. Every session a tab uses lives in the session server and is reached over
/// the bridge (<see cref="SessionContextManager"/>). <c>createSession</c> used to build a complete
/// in-process "companion" host per tab here — 6.6–10.9s each in the installed app, paid for every
/// tab on every reload — that no command ever ran on. Building one is the most expensive thing
/// this process can do; do not add a caller that does it on a user's critical path.
/// </para>
/// </summary>
public sealed class SessionManager : IDisposable
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private Session? _defaultSession;
    private readonly object _defaultLock = new();
    private readonly BeagleJobManager _jobManager;
    private bool _disposed;

    /// <summary>
    /// Shared job manager for all sessions
    /// </summary>
    public BeagleJobManager JobManager => _jobManager;

    public SessionManager()
    {
        // A job starts in the plugin runspace's cwd when there is one. Asking for a cwd must never
        // BUILD a runspace (seconds), so with none it is the process's own.
        _jobManager = new BeagleJobManager(() => _defaultSession?.GetCurrentDirectory() ?? Environment.CurrentDirectory);
    }

    /// <summary>
    /// Create a new session
    /// </summary>
    public Session CreateSession(string? name = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var session = new Session(name, _jobManager);
        _sessions[session.Id] = session;
        return session;
    }

    /// <summary>
    /// Get the default session, creating it if needed
    /// </summary>
    public Session GetOrCreateDefaultSession()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_defaultSession != null)
            return _defaultSession;

        lock (_defaultLock)
        {
            _defaultSession ??= CreateSession("Default");
            return _defaultSession;
        }
    }

    /// <summary>
    /// Get a session by ID
    /// </summary>
    public Session? GetSession(string id)
    {
        return _sessions.TryGetValue(id, out var session) ? session : null;
    }

    /// <summary>
    /// List all sessions
    /// </summary>
    public IReadOnlyList<Session> ListSessions()
    {
        return _sessions.Values.ToList();
    }

    /// <summary>
    /// Close and dispose a session
    /// </summary>
    public void CloseSession(string id)
    {
        if (_sessions.TryRemove(id, out var session))
        {
            session.Dispose();

            lock (_defaultLock)
            {
                if (_defaultSession?.Id == id)
                {
                    _defaultSession = null;
                }
            }
        }
    }

    /// <summary>
    /// Dispose all sessions
    /// </summary>
    public void DisposeAll()
    {
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();

        lock (_defaultLock)
        {
            _defaultSession = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeAll();
        _jobManager.Dispose();
    }
}

/// <summary>
/// Represents a single PowerShell session with history backed by PSReadLine
/// </summary>
public sealed class Session : IDisposable
{
    private readonly PowerShellHost _host;
    private readonly string? _historyFilePath;
    private bool _disposed;

    public string Id => _host.Id;
    public string Name => _host.Name;
    public bool PsBashModuleLoaded => _host.PsBashModuleLoaded;
    public string? PsBashLoadError => _host.PsBashLoadError;
    /// <inheritdoc cref="PowerShellHost.LanguageLimit"/>
    public string? LanguageLimit => _host.LanguageLimit;
    /// <inheritdoc cref="PowerShellHost.Refuse"/>
    internal void Refuse(params string[] names) => _host.Refuse(names);

    public Session(string? name = null, BeagleJobManager? jobManager = null, string? historyFilePath = null)
    {
        _host = new PowerShellHost(name, jobManager,
            converters: BeagleServices.Converters,
            services: BeagleServices.Registrations,
            environmentVariables: ResolveSessionEnvironment());
        _historyFilePath = historyFilePath;
    }

    private static Dictionary<string, string>? ResolveSessionEnvironment()
    {
        var path = ShellResolver.GetCurrentPath()       // Windows: registry
                ?? ShellResolver.GetLoginShellPath();    // Unix: login+interactive shell
        if (path == null) return null;
        return new Dictionary<string, string> { ["PATH"] = path };
    }

    /// <summary>
    /// Execute a command in this session
    /// </summary>
    public async Task ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            _host.SayLimitOnce(onOutput);
            await _host.ExecuteAsync(command, onOutput, onObject, onError, cancellationToken);
        }
        finally
        {
            // Append to PSReadLine history file for persistence across sessions
            PowerShellHost.AppendToHistoryFile(command, _historyFilePath);
        }
    }

    /// <summary>
    /// Cancel the current execution
    /// </summary>
    public void Cancel()
    {
        _host.Cancel();
    }

    /// <summary>
    /// Get command history from PSReadLine history file
    /// </summary>
    public IReadOnlyList<HistoryEntry> GetHistory()
    {
        var commands = PowerShellHost.ReadHistoryFile(historyFilePath: _historyFilePath);
        return commands
            .Select((cmd, idx) => new HistoryEntry
            {
                Index = idx + 1,
                Command = cmd,
                Timestamp = DateTime.MinValue // PSReadLine doesn't store timestamps
            })
            .ToList();
    }

    /// <summary>
    /// Get current working directory
    /// </summary>
    public string GetCurrentDirectory()
    {
        return _host.GetCurrentDirectory();
    }

    /// <summary>
    /// Get the underlying runspace for advanced operations (like job management)
    /// </summary>
    public System.Management.Automation.Runspaces.Runspace GetRunspace()
    {
        return _host.GetRunspace();
    }

    /// <summary>
    /// Get tab completions for the given input
    /// </summary>
    public TabCompletionResult? GetCompletions(string input, int cursorPosition,
        CancellationToken cancellationToken = default)
    {
        return _host.GetCompletions(input, cursorPosition, cancellationToken);
    }

    /// <summary>
    /// Get children of a directory
    /// </summary>
    public List<ObjectData> GetChildren(string directoryPath)
    {
        return _host.GetChildren(directoryPath);
    }

    /// <summary>
    /// Get all environment variables from the PowerShell session
    /// </summary>
    public Dictionary<string, string> GetEnvironmentVariables()
    {
        return _host.GetEnvironmentVariables();
    }

    /// <summary>
    /// Set an environment variable in the PowerShell session
    /// </summary>
    public bool SetEnvironmentVariable(string name, string value)
    {
        return _host.SetEnvironmentVariable(name, value);
    }

    /// <summary>
    /// Delete an environment variable from the PowerShell session
    /// </summary>
    public bool DeleteEnvironmentVariable(string name)
    {
        return _host.DeleteEnvironmentVariable(name);
    }

    /// <summary>
    /// Clear the screen registry (remove all tracked widget objects)
    /// </summary>
    public void ClearScreen()
    {
        _host.ClearScreen();
    }

    /// <summary>
    /// Get a PowerShell variable value by name
    /// </summary>
    public object? GetVariable(string name)
    {
        return _host.GetVariable(name);
    }

    /// <summary>
    /// Set a PowerShell variable value by name
    /// </summary>
    public void SetVariable(string name, object? value)
    {
        _host.SetVariable(name, value);
    }

    /// <summary>
    /// Get the screen objects registry
    /// </summary>
    public IReadOnlyDictionary<string, ObjectData> GetScreenObjects()
    {
        return _host.GetScreenObjects();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Dispose();
    }
}
