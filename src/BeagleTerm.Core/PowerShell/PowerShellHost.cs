using System.Management.Automation.Runspaces;
using System.Reflection;
using BeagleTerm.Policy;
using BeagleTerm.PowerShell.Types;
using PsBash.Core.Runtime;
using PsBash.Core.Transpiler;
using BashParseException = PsBash.Core.Parser.ParseException;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Manages an in-process PowerShell runspace with streaming output.
/// Delegates execution and completion concerns to internal engines.
/// </summary>
public sealed class PowerShellHost : IDisposable
{
    private readonly Runspace _runspace;
    // The host the local runspace runs under; its UI's prompts are answered per command (ExecuteAsync's prompts).
    private readonly Prompts.BeagleHost _beagleHost = new();
    // The session's secrets inside the shell (SPEC §5.4); null without a ps-bash that has ShellSecrets.
    private SessionSecrets? _secrets;
    private readonly IDisposable? _shellVariables;
    // Where this session is, for ps-bash; null for a remote runspace, which has no ps-bash.
    private readonly SessionFolder? _folder;
    private readonly PowerShellExecutionEngine _executionEngine;
    private readonly PowerShellCompletionEngine _completionEngine;
    private bool _disposed;
    // 1 while this host is counted in PowerShellActivity.LiveHosts; cleared once, atomically.
    private int _counted;

    // PsBash runtime module load status — tracked so callers can surface errors
    private bool _psBashModuleLoaded;
    private string? _psBashLoadError;

    /// <summary>
    /// ps-bash transpiles a bash <c>/tmp/x</c> path to <c>$env:TEMP\x</c>. On Unix hosts (the
    /// WSL and SSH session servers) <c>TEMP</c> is not part of the environment — <c>TMPDIR</c>
    /// is the convention — so an unset TEMP collapsed the transpiled argument to <c>\x</c> and
    /// every bash <c>/tmp</c> path read the wrong file. Give the process a Unix TEMP before any
    /// transpiled command can run. Idempotent, and a no-op on Windows, which already defines it.
    /// </summary>
    static PowerShellHost()
    {
        if (OperatingSystem.IsWindows())
        {
            // Pin the PROCESS-scope execution policy once, before any runspace opens, so script and
            // format files (PsBash's Format.ps1xml, the psm1) load under a default "Restricted"
            // Windows policy. SMA resolves the effective policy from a process-global cache filled
            // on the first runspace open, and a concurrent first open is racy (ps-bash:
            // docs/bugs/script-exit-code-lost-execution-policy-race.md); iss.ExecutionPolicy is
            // per-ISS and cannot seed that cache. This is the variable the per-runspace
            // `Set-ExecutionPolicy -Scope Process` it replaces already wrote, so child processes
            // see exactly what they saw before — just deterministically, and without a pipeline
            // per runspace.
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "Bypass");
            return;
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEMP")))
            return;

        // Path.GetTempPath() is TMPDIR when set, else /tmp — exactly the mapping the transpiled
        // path needs, since Invoke-Bash* normalizes the backslash to the host separator.
        var temp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, '/');
        Environment.SetEnvironmentVariable("TEMP", temp.Length == 0 ? "/" : temp);
    }

    // PsBash module path: the install's own files, else extracted once per process. Shared across all runspaces.
    private static readonly Lazy<(string? Path, string? Error)> _psBashModulePath = new(() =>
    {
        try
        {
            return (ShippedPsBashModule.Find(AppContext.BaseDirectory) ?? ModuleExtractor.ExtractEmbedded(), null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ps-bash-runtime] Failed to unpack the module: {ex.GetType().Name}: {ex.Message}");
            return (null, "BeagleTerm could not unpack its bash commands into your temporary folder" +
                (ex is UnauthorizedAccessException ? ": Windows does not let it write there." : $" ({ex.GetType().Name})."));
        }
    });

    public string Id { get; }
    public string Name { get; }

    // True for a host over a runspace on another machine (ForRemoteRunspace): no ps-bash, no
    // injected services, and no SessionStateProxy — every read is a pipeline.
    private readonly bool _remoteRunspace;

    /// <summary>See <see cref="PowerShellExecutionEngine.CommandsOnlyFor"/>: set by whoever learned the endpoint's language.</summary>
    public string? CommandsOnlyFor
    {
        get => _executionEngine.CommandsOnlyFor;
        set => _executionEngine.CommandsOnlyFor = value;
    }

    /// <summary>
    /// Whether the PsBash runtime module (Invoke-BashGrep, Invoke-BashHead, etc.)
    /// was successfully imported into this runspace.
    /// </summary>
    public bool PsBashModuleLoaded => _psBashModuleLoaded;

    /// <summary>
    /// Error message from the PsBash runtime module import, or null if it loaded successfully.
    /// </summary>
    public string? PsBashLoadError => _psBashLoadError;

    /// <summary>
    /// Why this session runs in PowerShell's limited mode, in words for the user; null when it doesn't
    /// (<see cref="PolicyRunspace"/>). Such a session is plain PowerShell: what BeagleTerm adds needs full language.
    /// </summary>
    public string? LanguageLimit { get; }

    private int _limitSaid;

    /// <summary>Hands <paramref name="onOutput"/> <see cref="LanguageLimit"/>, if any, once: with the user's first command, as pwsh says it at its start.</summary>
    public void SayLimitOnce(Action<OutputBlock> onOutput)
    {
        if (LanguageLimit is { } limit && Interlocked.Exchange(ref _limitSaid, 1) == 0)
            onOutput(new OutputBlock { Content = limit, Stream = OutputStream.Warning });
    }

    /// <summary>
    /// Optional sink for construction stage timings, as "stage=milliseconds" pairs.
    ///
    /// <para>
    /// A static hook rather than a constructor dependency: this type is used by both the GUI and
    /// the daemon and should not grow a logging parameter, but constructing it is by far the
    /// slowest thing the daemon does (~9s cold) and the cost is invisible from outside. An
    /// in-process measurement of the same code reports a fraction of it, so guessing from a test
    /// is how the wrong stage gets optimised.
    /// </para>
    /// </summary>
    public static Action<string>? StageLogger { get; set; }

    public PowerShellHost(
        string? name = null,
        BeagleJobManager? jobManager = null,
        IObjectTypeConverter[]? converters = null,
        IReadOnlyList<ServiceRegistration>? services = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        bool noPsBashProfile = false,
        string? defaultPsBashRcContent = null,
        SessionEnvironment? sessionEnvironment = null,
        IReadOnlyDictionary<string, string>? shellAliases = null)
    {
        Id = Guid.NewGuid().ToString();
        Name = name ?? $"Session-{Id[..8]}";
        SessionEnvironment = sessionEnvironment;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        long mark = 0;
        long Split()
        {
            var now = sw.ElapsedMilliseconds;
            var delta = now - mark;
            mark = now;
            return delta;
        }

        var iss = DefaultSessionState.Create();
        if (OperatingSystem.IsWindows())
            iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;

        // A session environment replaces the built-in Env: provider, which IS the process
        // environment every runspace in this process shares (see SessionEnvironment). Startup
        // files sourced below write through to the process, as they always did; from the end of
        // construction on, the session's writes are its own.
        if (sessionEnvironment is not null)
        {
            iss.Providers.Remove(SessionEnvironmentProvider.ProviderName, null);
            iss.Providers.Add(new SessionStateProviderEntry(
                SessionEnvironmentProvider.ProviderName, typeof(SessionEnvironmentProvider), null));
            sessionEnvironment.WriteThrough = true;
        }
        // The secret: drive ($secret:NAME), whichever ps-bash is loaded (SPEC §5.3).
        iss.Providers.Add(new SessionStateProviderEntry(
            SecretDriveProvider.ProviderName, typeof(SecretDriveProvider), null));
        // The pass-through the X-ray puts between pipeline stages (PipelineXrayPlan).
        iss.Commands.Add(new SessionStateCmdletEntry(
            Xray.PipelineXrayPlan.TapCommandName, typeof(Xray.XrayTapCommand), null));
        var issMs = Split();

        // Extracted once per process (a static Lazy); timed apart from the per-runspace import.
        var (modulePath, unpackError) = _psBashModulePath.Value;
        var extractMs = Split();

        // Set up proper PSModulePath so PowerShellGet and other modules are available
        var modulePaths = GetDefaultModulePaths();
        iss.EnvironmentVariables.Add(new SessionStateVariableEntry(
            "PSModulePath",
            string.Join(Path.PathSeparator, modulePaths),
            "Module search paths"));

        // Inject caller-provided environment variables (PATH, EDITOR, etc.). They land in the
        // PROCESS environment, which every runspace here shares. So never PSBASH_HOME: it says
        // where THIS host's rc file is, SourcePsBashRc reads it from the argument, and written to
        // the process it would point every later host at the same home.
        if (environmentVariables != null)
        {
            foreach (var (key, value) in environmentVariables)
                if (key != PsBashHomeVariable) iss.EnvironmentVariables.Add(new SessionStateVariableEntry(key, value, null));
        }

        // The host owns the registered services from here on: a service that holds a socket or a
        // DB connection (ApiService, DbService) must go down with the runspace that held it, and
        // a constructor that throws gives the caller no instance to dispose them through.
        _ownedServices = services?.Select(s => s.Service).OfType<IDisposable>().ToArray() ?? [];

        try
        {
            // A host with a user interface, so commands that ask (Read-Host, Get-Credential, -Confirm) are
            // answered by whoever ran them instead of failing outright (BeagleHost).
            _runspace = PolicyRunspace.Open(iss, _beagleHost, out var limit);
            LanguageLimit = limit;
        }
        catch
        {
            if (sessionEnvironment is not null) sessionEnvironment.WriteThrough = false;
            DisposeOwnedServices();
            throw;
        }
        var openMs = Split();

        // Everything below can throw (module extraction, function injection, rc sourcing).
        // The Dispose() path needs _executionEngine, which is not assigned yet, so a failure
        // here must close the runspace itself — an opened runspace whose constructor threw is
        // otherwise never released (no finalizer owns it).
        try
        {

        if (sessionEnvironment is not null)
        {
            SessionEnvironmentProvider.Bind(
                _runspace.SessionStateProxy.Provider.GetOne(SessionEnvironmentProvider.ProviderName),
                sessionEnvironment);
        }

        // Set initial location to user's home directory -- Directory.GetCurrentDirectory()
        // returns the .NET process CWD (e.g. C:\Windows on Windows) which is not useful.
        var initialPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Through the session-state API rather than a Set-Location pipeline (measured at ~610ms
        // cold): it is the same provider call without building and invoking a pipeline.
        try
        {
            // SetLocation(string) globs: a home such as C:\Users\a[1] is a wildcard pattern to it.
            _runspace.SessionStateProxy.Path.SetLocation(System.Management.Automation.WildcardPattern.Escape(initialPath));
        }
        catch
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Set-Location").AddParameter("LiteralPath", initialPath);
            ps.Invoke();
        }

        // $OutputEncoding is how PowerShell encodes text it PIPES INTO a native command's stdin.
        // ps-bash 0.11 carries non-UTF-8 bytes (`cat` of a binary file) as escaped-byte markers;
        // the default UTF-8 encoder turns those into U+FFFD, the RawBytes codec writes the original
        // byte back. Every valid-UTF-8 payload encodes identically either way.
        try { _runspace.SessionStateProxy.SetVariable("OutputEncoding", PsBash.Core.RawBytes.Encoding); }
        catch { /* the default UTF-8 is still correct for every valid-UTF-8 payload */ }

        var setLocationMs = Split();

        // Seed the reported cwd with the location the provider actually holds, not the string it
        // was given. The FileSystem provider corrects a path's casing to the directory's own, and
        // every cwd read after the first command comes from it: a home spelled differently by
        // the environment (NETWORK SERVICE's C:\WINDOWS\ServiceProfiles\… against the folder's
        // C:\Windows) used to report one spelling at start and the other after the first command,
        // so the file tree re-rooted on a "cd" nobody made and a new desktop's cwd matched no
        // `Set-Location $HOME`.
        string startCwd = initialPath;
        try
        {
            var held = _runspace.SessionStateProxy.Path.CurrentFileSystemLocation?.ProviderPath;
            if (!string.IsNullOrEmpty(held)) startCwd = held;
        }
        catch { /* the given path is still a correct (if differently spelled) answer */ }

        _executionEngine = new PowerShellExecutionEngine(_runspace, converters ?? [], startCwd);
        _completionEngine = new PowerShellCompletionEngine(_runspace, new OutputTypeRegistry());
        var enginesMs = Split();

        // The execution policy is already Bypass (Windows only): pinned for the process in the
        // static constructor and on the ISS above, before any script or format file loads.

        // ps-bash (ls, grep, find, etc. → typed objects with .BashText) is loaded from the
        // embedded, version-matched module bundled with this assembly — see
        // ImportPsBashModule() below, which runs after service-function injection. We do NOT
        // import the PSGallery "PsBash" module here: a host-installed copy can be a different
        // (older) version that shadows the embedded one and fails to load (e.g. a stale 0.1.0
        // whose PsBash.Cmdlets assembly won't load, breaking ls over SSH/WSL). PSGallery is
        // used only as a last-resort fallback when embedded extraction fails.

        // Inject job manager and define job functions if provided
        if (jobManager != null)
        {
            // In limited mode PowerShell's own job commands, which these stand in for, stay: but for Start-Job, which needs
            // a pwsh beside the engine, and there is none in an app that hosts it.
            if (LanguageLimit is null) InjectFunctions("__BeagleJobManager", jobManager, "JobFunctions.ps1", "job");
            else Refuse(["Start-Job"]);
        }

        // Inject caller-provided services and their PS functions
        if (services != null)
        {
            if (LanguageLimit is null)
                foreach (var svc in services)
                    InjectFunctions(svc.VariableName, svc.Service, svc.ScriptFile, svc.Category);
            else Refuse(services.Where(s => s.ScriptFile != SmartCdScript).SelectMany(s => CommandNames(LoadEmbeddedScript(s.ScriptFile))));
        }

        // Import the PsBash runtime module so transpiled commands can call
        // Invoke-BashGrep, Invoke-BashHead, etc. Silently skipped if extraction fails.
        var injectMs = Split();

        if (LanguageLimit is null)
        {
            ImportPsBashModule(modulePath, unpackError);
            InstallSmartCd();
        }
        else _psBashLoadError = LanguageLimit;
        var psbashMs = Split();

        // Source ~/.psbashrc (bash, transpiled) into the runspace so the user's
        // aliases, functions, and exported env are available — mirrors ps-bash's
        // interactive-shell startup rc. MUST run after ImportPsBashModule so the
        // Invoke-Bash* functions the rc transpiles to already exist. For a remote
        // SSH/WSL session this PowerShellHost runs inside the SessionServer on the
        // remote host, so it reads that host's ~/.psbashrc — tmux-architecture correct.
        // The aliases the user's own shell defined (~/.bashrc on a Linux host) go in first, so
        // the host's ~/.psbashrc, sourced next, can still redefine any of them.
        if (!noPsBashProfile)
        {
            ImportShellAliases(shellAliases);
            // The file is outside any line: a cd in it must not leave the process in the folder it names.
            var before = CurrentProcessFolder();
            try { SourcePsBashRc(environmentVariables, defaultPsBashRcContent); }
            finally
            {
                // The daemon's own (it gives each session an environment) always; another process only when it was moved.
                if (sessionEnvironment is not null || CurrentProcessFolder() != before) ProcessFolder.Settle();
            }
        }
        var rcMs = Split();

        if (sessionEnvironment is not null)
        {
            // After the rc: a lookup action the user's rc installed is kept behind ours.
            SessionEnvironmentCommandBinder.Install(_runspace, sessionEnvironment);
            sessionEnvironment.WriteThrough = false;
            // ps-bash's own reads and writes of a variable: the same store as $env: in this session.
            if (LanguageLimit is null) _shellVariables = SessionShellVariables.Attach(_runspace, sessionEnvironment);
        }

        // From here on, where this session is: PWD, OLDPWD and pwd are its own, whatever other sessions do.
        _folder = SessionFolder.Follow(_runspace, sessionEnvironment);

        // After the binder, which it wraps: a program that would write straight to the screen runs on the host's
        // terminal when the session gave the runspace one (PsBash.Core.HostTerminal; the daemon's SessionHostTerminal).
        // Inert until a terminal is registered, so a GUI-side or test host is unchanged.
        var shellSecretsType = LanguageLimit is null ? InstallHostTerminalLookup() : null;
        InstallSessionSecrets(shellSecretsType, sessionEnvironment is not null);

        // Last, so it answers only a name every other lookup left unresolved: a Windows script's curl.exe on a
        // Linux or macOS host runs curl (NativeExeAliases).
        NativeExeAliases.Install(_runspace, sessionEnvironment is not null
            ? sessionEnvironment.ResolveExecutable
            : NativeExeAliases.FindOnProcessPath);

        // `bc` for bctl, with the user's profile only and only where the host has no bc (BctlShortName).
        if (!noPsBashProfile) DefineBctlShortName(sessionEnvironment);

        StageLogger?.Invoke(
            $"PowerShellHost '{Name}' constructed in {sw.ElapsedMilliseconds}ms " +
            $"(iss={issMs} psbashExtract={extractMs} " +
            $"runspaceOpen={openMs} setLocation={setLocationMs} engines={enginesMs} " +
            $"inject={injectMs} psbashModule={psbashMs} psbashrc={rcMs})");
        }
        catch
        {
            if (sessionEnvironment is not null) sessionEnvironment.WriteThrough = false;
            _shellVariables?.Dispose();
            try { _runspace.Close(); } catch { }
            _runspace.Dispose();
            DisposeOwnedServices();
            throw;
        }

        // Counted only once construction has succeeded: a constructor that throws leaves no
        // instance to dispose, so counting it earlier would leak one per failure.
        _counted = 1;
        PowerShellActivity.HostConstructed();
    }

    /// <summary>
    /// A host over <paramref name="openedRunspace"/>, a runspace on another machine that the caller
    /// has already opened (PowerShell remoting). Execution, completion and cwd tracking work as for
    /// a local host — each is a pipeline — and output arrives as deserialized PSObjects, which the
    /// converters render like any other object. The host owns the runspace from here on.
    /// </summary>
    /// <param name="busyIn">Set when a command still runs in it: where the session was, as far as it is known. A question
    /// would wait for that command's end and hold its output back; the folder is read when the command has ended.</param>
    public static PowerShellHost ForRemoteRunspace(Runspace openedRunspace,
        IObjectTypeConverter[]? converters = null, string? name = null, string? busyIn = null)
    {
        ArgumentNullException.ThrowIfNull(openedRunspace);
        if (openedRunspace.RunspaceStateInfo.State != RunspaceState.Opened)
            throw new InvalidOperationException("The remote runspace is not open");
        return new PowerShellHost(openedRunspace, converters ?? [], name, busyIn);
    }

    /// <summary>
    /// Stands in for a session on another computer that is not connected. Its runspace is closed, and a closed one never
    /// opens again: whatever is sent to it fails, so nothing meant for the other computer can run on this one.
    /// </summary>
    /// <param name="cwd">Where the session was there, as far as it is known.</param>
    public static PowerShellHost NotConnected(string? cwd, IObjectTypeConverter[]? converters = null, string? name = null)
    {
        var closed = PolicyRunspace.Open(InitialSessionState.Create());
        closed.Close();
        return new PowerShellHost(closed, converters ?? [], name, string.IsNullOrEmpty(cwd) ? "~" : cwd);
    }

    private PowerShellHost(Runspace remoteRunspace, IObjectTypeConverter[] converters, string? name, string? knownCwd = null)
    {
        Id = Guid.NewGuid().ToString();
        Name = name ?? $"Remote-{Id[..8]}";
        SessionEnvironment = null;
        _ownedServices = [];
        _runspace = remoteRunspace;
        _remoteRunspace = true;
        _psBashLoadError = "ps-bash runs in this computer's PowerShell, not in a remote runspace";

        // The remote side's own location (its home, for a fresh session): no local directory
        // means anything over there.
        var initialCwd = knownCwd ?? "~";
        if (knownCwd is null) try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Get-Location");
            if (ps.Invoke().FirstOrDefault()?.ToString() is { Length: > 0 } where) initialCwd = where;
        }
        catch
        {
            // A first read that fails leaves "~"; the next command refreshes it.
        }

        _executionEngine = new PowerShellExecutionEngine(_runspace, converters, initialCwd, remoteRunspace: true);
        _completionEngine = new PowerShellCompletionEngine(_runspace, new OutputTypeRegistry());
        _counted = 1;
        PowerShellActivity.HostConstructed();
    }

    /// <summary>
    /// This host's own environment, when it was built with one: what its <c>Env:</c> drive and
    /// its native commands see. Null for a host that shares the process environment.
    /// </summary>
    public SessionEnvironment? SessionEnvironment { get; }

    private readonly IDisposable[] _ownedServices;

    private void DisposeOwnedServices()
    {
        foreach (var service in _ownedServices)
        {
            try { service.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Execute a PowerShell command with streaming callbacks
    /// </summary>
    public Task ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default,
        Action<Xray.XrayReport>? onXray = null,
        Prompts.IConsolePromptHandler? prompts = null,
        bool listingRows = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // What the host holds now: a lease that arrived, rotated or expired since the last command.
        _secrets?.Sync();
        // Prompts belong to the command's own turn: installed with the turn's token, so a cancel ends an open prompt,
        // and removed when it ends, so a later pipeline (a completion, a read) can never be answered by this caller.
        // A remote runspace's prompts go to ITS host on the other machine, not to this one.
        return _executionEngine.ExecuteAsync(command, onOutput, onObject, onError, cancellationToken, onXray: onXray, listingRows: listingRows,
            beginTurn: _remoteRunspace ? null : token => _beagleHost.Prompts.Begin(prompts, token,
                line => onOutput(new OutputBlock { Content = line, Stream = OutputStream.Information })));
    }

    /// <summary>
    /// Tells ps-bash's commands whether what runs next is transpiled bash, where the shell has expanded every pattern
    /// already and what is left is a name: without it, <c>chmod a-w '*'</c> changed every file. Said for each line, not
    /// once: a line that runs as PowerShell calls the same commands with patterns nobody has expanded
    /// (<c>foreach ($f in (ls *.cs)) {…}</c>).
    /// </summary>
    private void SetOperandsExpanded(bool expanded) =>
        _runspace.SessionStateProxy.SetVariable("__BashOperandsExpanded", expanded);

    /// <summary>
    /// Runs <paramref name="run"/> (which executes <paramref name="command"/>) as a line of this session: with the process in
    /// its folder, and takes the process out of it however that ends (<see cref="SessionFolder"/>). Returns null, or why
    /// the command was not run. Only while no pipeline runs.
    /// </summary>
    internal async Task<string?> RunInOwnFolderAsync(string command, bool bashMode, Func<Task> run)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_folder is not { } folder)
        {
            await run();
            return null;
        }
        try
        {
            if (folder.BeginCommand(command, bashMode) is { } why) return why;
            SetOperandsExpanded(bashMode && IsGenuineBashTranspilation(command));
            await run();
            return null;
        }
        finally { folder.EndCommand(); }
    }

    /// <summary>This runspace's host user interface: what answers a running command's prompts.</summary>
    public Prompts.BeagleHostUserInterface PromptUI => _beagleHost.Prompts;

    /// <summary>
    /// The live objects behind recent result rows, by row id: what a grid selection becomes as <c>$sel</c>, and
    /// what a cell edit names. Needs no runspace (a snapshot of references).
    /// </summary>
    public ResultObjectIndex ResultObjects => _executionEngine.ResultObjects;

    /// <summary>
    /// Cancel the currently executing command
    /// </summary>
    public void Cancel()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _executionEngine.Cancel();
    }

    /// <summary>
    /// After a remote runspace reconnected, picks the command that was running when it dropped back
    /// up, so its output continues into the same block. True when there was one to resume.
    /// </summary>
    /// <summary>
    /// Streams the output of <paramref name="running"/> — a command left running in a disconnected
    /// session this host's runspace reattached to — through the same handlers a command typed here
    /// would use, until it ends. Remote runspaces only.
    /// </summary>
    public Task ResumeAdoptedAsync(
        System.Management.Automation.PowerShell running,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_remoteRunspace) throw new InvalidOperationException("Only a remote runspace has commands to resume");
        return _executionEngine.ExecuteAsync("", onOutput, onObject, onError, cancellationToken, adopt: running);
    }

    public bool ResumeDisconnected()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _remoteRunspace && _executionEngine.ResumeDisconnected();
    }

    /// <summary>
    /// Get the current working directory (returns cached value, safe to call during pipeline execution).
    /// </summary>
    public string GetCurrentDirectory() => _executionEngine.GetCurrentDirectory();

    /// <inheritdoc cref="PowerShellExecutionEngine.LocationReadFailure"/>
    public string? LocationReadFailure => _executionEngine.LocationReadFailure;

    /// <inheritdoc cref="PowerShellExecutionEngine.RereadLocation"/>
    public void RereadLocation() => _executionEngine.RereadLocation();

    internal Action? BeforeLocationReadForTest
    {
        set => _executionEngine.BeforeLocationReadForTest = value;
    }

    /// <summary>
    /// Set the current working directory. Used to sync CWD from the client
    /// when the remote host's directory may have drifted (e.g., after a PTY session).
    /// Must only be called when no pipeline is running.
    /// </summary>
    /// <returns>Null when the directory was entered, else the reason it was not.</returns>
    public string? SetCurrentDirectory(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.SetCurrentDirectory(path);
    }

    /// <summary>
    /// Get tab completions for the given input at the specified cursor position.
    /// </summary>
    public TabCompletionResult? GetCompletions(string input, int cursorPosition,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _completionEngine.GetCompletions(input, cursorPosition, cancellationToken);
    }

    /// <summary>
    /// Runs one command-name completion (<c>Get-Proc</c>) and one parameter completion
    /// (<c>Get-ChildItem -</c>) to completion, so the user's first Tab is not the one that pays
    /// for command discovery.
    ///
    /// <para>
    /// The first command-name completion in a process analyses every module on the path (the
    /// module analysis cache is process-wide), and on a cold daemon that overran the 2s budget a
    /// real completion has (<c>PowerShellCompletionEngine.CompletionTimeoutMs</c>): the reply came
    /// back with no native completions at all. That budget is right — it bounds how long Tab can
    /// hold the runspace ahead of the user's next command — so the cost is paid here instead,
    /// under <paramref name="budget"/>, on a host no session is using yet. Never call this on a
    /// host a session is using: it runs pipelines on the runspace.
    /// </para>
    /// </summary>
    /// <returns>A one-line timing summary for the caller's log.</returns>
    public string WarmCompletions(TimeSpan budget)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var command = _completionEngine.WarmNative("Get-Proc", 8, budget);
        var commandMs = sw.ElapsedMilliseconds;
        sw.Restart();
        var parameter = _completionEngine.WarmNative("Get-ChildItem -", 15, budget);
        var parameterMs = sw.ElapsedMilliseconds;
        return $"command={commandMs}ms{(command ? "" : " (no matches)")} " +
            $"parameter={parameterMs}ms{(parameter ? "" : " (no matches)")}";
    }

    /// <summary>
    /// Checks whether the cursor is at a trailing-pipe position.
    /// </summary>
    internal static bool IsAtPipePosition(string input, int cursorPosition)
        => PowerShellCompletionEngine.IsAtPipePosition(input, cursorPosition);

    /// <summary>
    /// Get children of a directory path
    /// </summary>
    public List<ObjectData> GetChildren(string directoryPath, bool listingRows = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.GetChildren(directoryPath, listingRows);
    }

    /// <summary>Every member of the object behind a row (<see cref="PowerShellExecutionEngine.GetRowDetails"/>).</summary>
    public ObjectData? GetRowDetails(string rowId, string? path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.GetRowDetails(rowId, path);
    }

    /// <summary>
    /// Get all environment variables from the PowerShell session
    /// </summary>
    public Dictionary<string, string> GetEnvironmentVariables()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.GetEnvironmentVariables();
    }

    /// <summary>
    /// Set an environment variable in the PowerShell session
    /// </summary>
    public bool SetEnvironmentVariable(string name, string value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.SetEnvironmentVariable(name, value);
    }

    /// <summary>
    /// Delete an environment variable from the PowerShell session
    /// </summary>
    public bool DeleteEnvironmentVariable(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.DeleteEnvironmentVariable(name);
    }

    /// <summary>
    /// Get the screen objects registry (for control socket access)
    /// </summary>
    public IReadOnlyDictionary<string, ObjectData> GetScreenObjects()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.GetScreenObjects();
    }

    /// <summary>
    /// Clear the screen registry (remove all tracked widget objects)
    /// </summary>
    public void ClearScreen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _executionEngine.ClearScreen();
    }

    /// <summary>
    /// Get a PowerShell variable value by name
    /// </summary>
    public object? GetVariable(string name)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_remoteRunspace)
            return _runspace.SessionStateProxy.GetVariable(name);

        // A remote runspace has no SessionStateProxy (PSNotSupportedException): ask it.
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddCommand("Get-Variable").AddParameter("Name", name).AddParameter("ValueOnly")
          .AddParameter("Scope", "Global").AddParameter("ErrorAction", "SilentlyContinue");
        var result = ps.Invoke();
        return result.Count == 0 ? null : result.Count == 1 ? result[0] : result.ToArray();
    }

    /// <summary>
    /// Set a PowerShell variable value by name
    /// </summary>
    public void SetVariable(string name, object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_remoteRunspace)
        {
            _runspace.SessionStateProxy.SetVariable(name, value);
            return;
        }

        // The value is serialized to the remote side, as any argument is.
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddCommand("Set-Variable").AddParameter("Name", name).AddParameter("Value", value)
          .AddParameter("Scope", "Global");
        ps.Invoke();
    }

    /// <summary>
    /// Get the underlying runspace for advanced operations
    /// </summary>
    public Runspace GetRunspace() => _runspace;

    /// <summary>
    /// Installs ps-bash's program lookup: <c>ShellSecretsSession.Install</c> where ps-bash has session
    /// secrets (the same hook, plus how a session's secrets find their runspace), else
    /// <c>HostTerminalLookup.Install</c>. Returns the <c>PsBash.Core.ShellSecrets</c> type the runspace
    /// resolves, or null when this ps-bash has none.
    /// </summary>
    private Type? InstallHostTerminalLookup()
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddScript(
                "if ('PsBash.Cmdlets.ShellSecretsSession' -as [type]) { " +
                "[PsBash.Cmdlets.ShellSecretsSession]::Install($ExecutionContext.InvokeCommand) } " +
                "elseif ('PsBash.Cmdlets.HostTerminalLookup' -as [type]) { " +
                "[PsBash.Cmdlets.HostTerminalLookup]::Install($ExecutionContext.InvokeCommand) }; " +
                "if ('PsBash.Cmdlets.ShellSecretsSession' -as [type]) { 'PsBash.Core.ShellSecrets' -as [type] }");
            return ps.Invoke().Select(o => o?.BaseObject).OfType<Type>().FirstOrDefault();
        }
        catch (Exception ex)
        {
            StageLogger?.Invoke($"host terminal lookup not installed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Null when it no longer exists (Unix).</summary>
    private static string? CurrentProcessFolder()
    {
        try { return Environment.CurrentDirectory; }
        catch (IOException) { return null; }
    }

    private void InstallSessionSecrets(Type? shellSecretsType, bool hasSessionEnvironment)
    {
        _secrets = SessionSecrets.TryCreate(_runspace, shellSecretsType);
        if (_secrets is null) return;
        if (hasSessionEnvironment)
            SessionEnvironmentProvider.BindSecrets(
                _runspace.SessionStateProxy.Provider.GetOne(SessionEnvironmentProvider.ProviderName), _secrets);
        _secrets.Sync();
    }

    /// <summary>Whether this session's shell holds secrets now (ps-bash has them and the host lent some).</summary>
    internal bool HoldsShellSecrets
    {
        get { _secrets?.Sync(); return _secrets?.Any == true; }
    }

    /// <summary>
    /// Attempt to transpile a command as bash, checking that the PsBash runtime
    /// module is available. Returns the transpiled PowerShell string if the
    /// transpiler produced a genuine transformation, or null if the module isn't
    /// loaded, the input is not valid bash, or the transpiler only passed through.
    /// </summary>
    public string? TryTranspileBash(string command)
    {
        // ps-bash's Invoke-Bash* functions exist only in a local runspace.
        if (_remoteRunspace) return null;
        // Refused rather than run as PowerShell, which could read the same line as something else.
        if (LanguageLimit is not null) return TranspileBashStatic(command) is null ? null : $"throw '{BashInLimitedMode}'";
        if (!_psBashModuleLoaded)
        {
            if (_psBashLoadError != null)
                Console.Error.WriteLine($"[ps-bash] Transpilation skipped: {_psBashLoadError}");
            return null;
        }

        return TranspileBashStatic(command);
    }

    internal const string BashInLimitedMode =
        "This is a bash command. BeagleTerm runs those with full PowerShell, and this session runs in the limited mode (Constrained Language Mode). " +
        "Switch the input from bash to PS and use the PowerShell command.";

    /// <summary>
    /// Pure transpilation without runtime module check. Used by callers that
    /// do not have access to an instance (e.g., static test helpers).
    /// </summary>
    public static string? TranspileBashStatic(string command)
    {
        if (PowerShellStage.In(command) || PowerShellAssignment.In(command) || PowerShellValue.In(command)) return null;
        try
        {
            var result = BashTranspiler.Transpile(command);

            // A line that starts with `NAME=value` has no PowerShell reading at all (it would be a
            // command named "NAME=value"), so its transpilation is taken whatever it contains:
            // `VAR=x` becomes `$env:VAR = "x"`, which names no ps-bash helper.
            if (result != null && (IsGenuineBashTranspilation(result) || CommandAliasResolver.StartsWithAssignment(command))
                && !PowerShellFunction.Defines(command, result))
                return SessionFolder.Rebase(KeepObjectsForObjectCmdlets(result));

            return null;
        }
        catch (BashParseException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the transpiler's output runs one of ps-bash's own builtins — an <c>Invoke-Bash*</c>
    /// command, the variable store / shell state behind <c>export</c>, <c>readonly</c>,
    /// <c>declare</c> and <c>( … )</c>, or its native-stdin plumbing — which is what says the line
    /// was written as bash rather than merely parsing as bash.
    ///
    /// <para>
    /// Only <c>Invoke-Bash</c> used to count, and several builtins the transpiler implements inline
    /// name none: <c>export X=1</c> is <c>$env:X = "1"; [PsBash.Cmdlets.BashVariableStore]::Export('X')</c>,
    /// <c>(exit 5)</c> saves <c>[PsBash.Cmdlets.BashShellState]</c>, <c>cmd &lt; /dev/null</c> wraps
    /// <c>Enter-BashNativeStdin</c>. Each was refused, and the line ran as PowerShell text: "export
    /// is not recognized", "The '&lt;' operator is reserved", and nothing was set.
    /// </para>
    ///
    /// <para>
    /// PsBash 0.15 follows every resolved command with a signal check,
    /// <c>; if ([PsBash.Cmdlets.ShellSignalPoll]::Pending) { Invoke-BashPendingSignals }</c>. That
    /// trailer names an <c>Invoke-Bash</c> function too, so a PowerShell assignment such as
    /// <c>$x = "v"</c> — bash reads it as running the command named by the empty <c>$x</c> — passed
    /// for bash and ran as <c>&amp; (Resolve-BashCommand …) = "v"</c>: "The term '=' is not
    /// recognized", and <c>$env:FOO = …</c> set nothing. The trailer is bookkeeping, not evidence,
    /// so it is removed before looking.
    /// </para>
    /// </summary>
    internal static bool IsGenuineBashTranspilation(string transpiled) =>
        PsBashRuntimeUse.IsMatch(SignalPollTrailer.Replace(transpiled, string.Empty));

    // The two kinds of evidence that hold inside a function as well. The third, the native-stdin plumbing, does not:
    // ps-bash puts it around every program in a function, however the line was written.
    internal static bool UsesBashCommand(string transpiled) =>
        SignalPollTrailer.Replace(transpiled, string.Empty).Contains("Invoke-Bash", StringComparison.Ordinal);

    internal static bool UsesBashShellState(string transpiled) =>
        transpiled.Contains("[PsBash.Cmdlets.BashVariableStore]", StringComparison.Ordinal)
        || transpiled.Contains("[PsBash.Cmdlets.BashShellState]", StringComparison.Ordinal);

    // A PowerShell line that happens to parse as bash (`$x = "v"` → `& (Resolve-BashCommand …) = "v"`,
    // `Get-ChildItem -Filter *.cs` → `ConvertTo-BashGlob`) uses only the word-expansion helpers,
    // which this deliberately does not list. Nor is every [PsBash.*] type evidence: a lone `cd`
    // transpiles to `[PsBash.Cmdlets.BashRuntime]::CdBase(…)` and must stay untranspiled, so it
    // reaches the session's own `cd` (the smart cd wraps it).
    private static readonly System.Text.RegularExpressions.Regex PsBashRuntimeUse = new(
        @"Invoke-Bash|\[PsBash\.Cmdlets\.(?:BashVariableStore|BashShellState)\]|Enter-BashNativeStdin",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant |
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex SignalPollTrailer = new(
        @"if\s*\(\s*\[PsBash\.Cmdlets\.ShellSignalPoll\]::Pending\s*\)\s*\{\s*Invoke-BashPendingSignals\s*\}",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant |
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Removes the text flattening the transpiler puts in front of a PowerShell cmdlet that
    /// consumes OBJECTS.
    ///
    /// <para>
    /// To the transpiler anything it does not implement is a native program, and a native
    /// program reads text, so <c>ls /tmp | Select-Object -First 3</c> comes back as
    /// <c>Invoke-BashLs /tmp | ForEach-Object { Get-BashText $_ } | Select-Object -First 3</c>:
    /// three file names as plain lines where the same command with a script block in it
    /// (<c>ls /tmp | Where-Object { $true }</c>, which is not valid bash and so is never
    /// transpiled) renders the rich table. The row a user gets must not depend on whether their
    /// pipeline happened to parse as bash.
    /// </para>
    /// <para>
    /// Deliberately narrow: only cmdlets whose whole job is to shape objects. A cmdlet that
    /// reads text (<c>Select-String</c>, <c>Out-File</c>, <c>Set-Content</c>) keeps the
    /// flattening, because for those the bash text IS the right input.
    /// </para>
    /// </summary>
    internal static string KeepObjectsForObjectCmdlets(string transpiled) =>
        BashTextBeforeObjectCmdlet.Replace(
            BashNativeStdinBeforeObjectCmdlet.Replace(transpiled, "| "), "| ");

    /// <summary>The cmdlets whose whole job is to shape objects (a whole name, never a prefix).</summary>
    internal const string ObjectCmdletNames =
        @"(?:[A-Za-z]+-Object|Format-[A-Za-z]+|ConvertTo-[A-Za-z]+|Export-[A-Za-z]+|Get-Member|Out-GridView)";

    private const System.Text.RegularExpressions.RegexOptions FlatteningOptions =
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant |
        System.Text.RegularExpressions.RegexOptions.Compiled;

    // PsBash up to 0.11.x: `| ForEach-Object { Get-BashText $_ } | Select-Object …`. Still matched,
    // because a session server on a host that was not redeployed can run an older module.
    private static readonly System.Text.RegularExpressions.Regex BashTextBeforeObjectCmdlet = new(
        @"\|\s*ForEach-Object\s*\{\s*Get-BashText\s+\$_\s*\}\s*\|\s*" +
        @"(?=" + ObjectCmdletNames + @"(?![\w-]))",
        FlatteningOptions);

    // PsBash 0.12+: `| ConvertTo-BashNativeStdin 'Select-Object' | Select-Object …`. The helper takes the
    // downstream command's NAME and renders the stream as native stdin text — for a cmdlet too, which
    // is the same flattening. The quotes make the name match exact, so `'Select-ObjectFoo'` is left alone.
    private static readonly System.Text.RegularExpressions.Regex BashNativeStdinBeforeObjectCmdlet = new(
        @"\|\s*ConvertTo-BashNativeStdin\s+'" + ObjectCmdletNames + @"'\s*\|\s*",
        FlatteningOptions);

    /// <summary>
    /// Get default PowerShell module paths for the current platform
    /// </summary>
    private static List<string> GetDefaultModulePaths()
    {
        var paths = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsWindows())
        {
            paths.Add(Path.Combine(home, "Documents", "PowerShell", "Modules"));
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            paths.Add(Path.Combine(programFiles, "PowerShell", "Modules"));
            var psHome = Environment.GetEnvironmentVariable("PSHOME")
                ?? Path.Combine(programFiles, "PowerShell", "7");
            paths.Add(Path.Combine(psHome, "Modules"));
        }
        else
        {
            paths.Add(Path.Combine(home, ".local", "share", "powershell", "Modules"));
            paths.Add("/usr/local/share/powershell/Modules");
            var psHomeCandidates = new[]
            {
                "/opt/microsoft/powershell/7",
                "/usr/lib/powershell",
                "/snap/powershell/current/opt/powershell"
            };
            foreach (var candidate in psHomeCandidates)
            {
                var modulesPath = Path.Combine(candidate, "Modules");
                if (Directory.Exists(modulesPath))
                {
                    paths.Add(modulesPath);
                    break;
                }
            }
        }

        var existingPath = Environment.GetEnvironmentVariable("PSModulePath");
        if (!string.IsNullOrEmpty(existingPath))
        {
            foreach (var p in existingPath.Split(Path.PathSeparator))
            {
                if (!string.IsNullOrEmpty(p) && !paths.Contains(p))
                {
                    paths.Add(p);
                }
            }
        }

        return paths;
    }

    private void LoadPsBash()
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddScript("Import-Module PsBash -Global -DisableNameChecking -ErrorAction Stop");
            ps.Invoke();

            if (ps.HadErrors)
            {
                foreach (var error in ps.Streams.Error)
                    Console.Error.WriteLine($"[ps-bash] Failed to load: {error}");
                Console.Error.WriteLine("[ps-bash] Install with: Install-Module PsBash -Scope CurrentUser");
            }
        }
        catch
        {
            // PsBash is optional; ImportPsBashModule will attempt embedded fallback
        }
    }

    /// <summary>
    /// Imports the embedded, version-matched PsBash runtime into the session.
    ///
    /// <para>
    /// ps-bash's own host instead registers the cmdlets and format data on the ISS and runs the
    /// psm1 as script text. Both were tried here and measured no faster — slower in every run: script
    /// text re-parses ~160 KB per runspace where Import-Module of a file reuses PowerShell's per-path
    /// parse cache, and ISS cmdlet/format entries moved cost into every runspace open. Revisit with
    /// the stage timings (psbashExtract / psbashModule) rather than by assumption.
    /// </para>
    /// </summary>
    private void ImportPsBashModule(string? modulePath, string? unpackError)
    {
        if (modulePath == null)
        {
            // Embedded extraction failed — fall back to a host-installed (PSGallery) module
            // so ps-bash commands still work where one happens to be present.
            _psBashLoadError = unpackError;
            LoadPsBash();
            _psBashModuleLoaded = false;
            return;
        }

        try
        {
            // Import the embedded PsBash.Cmdlets binary FIRST, by path. The psm1 decides whether to
            // load its companion dll with `Get-Command Invoke-BashBasename`, and that lookup
            // AUTOLOADS from PSModulePath: a user-installed PsBash.Cmdlets (a newer local build)
            // answered it, the embedded dll was never imported, and the user's cmdlets then failed
            // against this process's PsBash.Transpiler ("Could not load type
            // 'PsBash.Core.RawBytes'"). With the version-matched cmdlets already loaded the lookup
            // finds them and nothing is autoloaded.
            var cmdletsDll = Path.Combine(Path.GetDirectoryName(modulePath)!, "PsBash.Cmdlets.dll");
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            if (File.Exists(cmdletsDll))
            {
                ps.AddCommand("Import-Module").AddParameter("Name", cmdletsDll).AddParameter("Global");
                ps.Invoke();
                ps.Commands.Clear();
            }
            ps.AddCommand("Import-Module").AddParameter("Name", modulePath).AddParameter("PassThru");
            var imported = ps.Invoke();
            ps.Commands.Clear();
            // Import-Module reports a refusal (an execution policy, a blocked file) on the error stream and returns.
            // Without a module every bash command would then fail one by one, with nothing having said why.
            foreach (var error in ps.Streams.Error)
                Console.Error.WriteLine($"[ps-bash-runtime] import: {error}");
            if (imported.Count == 0)
            {
                var first = ps.Streams.Error.FirstOrDefault();
                _psBashLoadError = PowerShellBlock.Explain(first) ?? first?.Exception?.Message ?? "PowerShell did not load the module and gave no reason.";
                _psBashModuleLoaded = false;
                return;
            }

            // ps-bash drops the psm1's Invoke-BashGrep / Invoke-BashSed function proxies in its own
            // host. They exist for DIRECT PowerShell calls (keeping the binder out of a repeated
            // `-e`); transpiled bash single-quotes every flag and never needs them, and the extra
            // steppable-pipeline hop stops `grep -q` / `grep -m N` / `sed q` from ending their
            // producer early. `& { }` keeps the loop variable from shadowing a bash variable.
            ps.AddScript(
                "& { foreach ($proxy in 'Invoke-BashGrep','Invoke-BashSed') { " +
                "if (Microsoft.PowerShell.Core\\Get-Command $proxy -CommandType Cmdlet -ErrorAction SilentlyContinue) { " +
                "Microsoft.PowerShell.Management\\Remove-Item -LiteralPath \"Function:\\$proxy\" -ErrorAction SilentlyContinue } } }");
            ps.Invoke();

            _psBashModuleLoaded = true;
        }
        catch (Exception ex)
        {
            _psBashModuleLoaded = false;
            _psBashLoadError = PowerShellBlock.WithExplanation(ex.Message, (ex as System.Management.Automation.RuntimeException)?.ErrorRecord);
            Console.Error.WriteLine($"[ps-bash-runtime] Failed to import module: {ex.Message}");
        }
    }

    /// <summary>Overrides the home folder <c>.psbashrc</c> is read from, as in ps-bash.</summary>
    private const string PsBashHomeVariable = "PSBASH_HOME";

    /// <summary>
    /// The <c>~/.psbashrc</c> a host constructed with <paramref name="environmentVariables"/>
    /// sources. Public so a caller that keeps a built host for later (the daemon's spare host)
    /// can tell whether the file has changed since — the one place this is decided.
    /// </summary>
    public static string ResolvePsBashRcPath(IReadOnlyDictionary<string, string>? environmentVariables)
    {
        // Home resolution mirrors ps-bash: PSBASH_HOME overrides the real user profile so
        // the rc can be isolated (tests, sandboxes) without touching ~. Prefer the session's
        // injected environment over the process env — that keeps parallel sessions/tests from
        // racing on a shared process-level variable.
        string home;
        if (environmentVariables != null
            && environmentVariables.TryGetValue(PsBashHomeVariable, out var injectedHome)
            && !string.IsNullOrEmpty(injectedHome))
        {
            home = injectedHome;
        }
        else
        {
            home = Environment.GetEnvironmentVariable(PsBashHomeVariable)
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        return Path.Combine(home, ".psbashrc");
    }

    /// <summary>The user-shell aliases this host defined, by name (<see cref="ImportShellAliases"/>).</summary>
    public IReadOnlyList<string> ImportedShellAliases { get; private set; } = [];

    /// <summary>
    /// Defines the aliases the user's interactive shell reported
    /// (<c>UserShellEnvironment.Snapshot.ShellAliases</c>) as ps-bash aliases, the same as an
    /// <c>alias</c> line in <c>~/.psbashrc</c> would.
    ///
    /// <para>
    /// ps-bash cannot source a real <c>~/.bashrc</c>: the average one sources
    /// <c>/usr/share/bash-completion/bash_completion</c>, <c>nvm.sh</c> or a conda hook, evals
    /// <c>dircolors</c> and <c>lesspipe</c>, sets <c>shopt</c>s and a prompt — bash programs, not
    /// configuration. So bash runs it (the daemon's environment probe already does, once), and
    /// what it leaves behind is imported: its PATH and exports into the process, its aliases here.
    /// Before this, an alias in <c>~/.bashrc</c> existed only for a host that also had a
    /// <c>~/.psbashrc</c> repeating it — <c>cdsp</c> on an SSH host was "not found on PATH".
    /// </para>
    /// <para>
    /// An alias is skipped when its name is already one of this session's commands: one the
    /// transpiler emulates (<c>ls</c>, <c>grep</c>, <c>cd</c>) or a function or alias already in
    /// the runspace. Ubuntu's stock <c>alias ls='ls --color=auto'</c>
    /// exists to colour GNU ls's text; taken literally it would replace ps-bash's typed listing.
    /// Shell functions are not imported: their bodies are bash programs, which is the problem
    /// this avoids.
    /// </para>
    /// </summary>
    private void ImportShellAliases(IReadOnlyDictionary<string, string>? aliases)
    {
        if (!_psBashModuleLoaded || aliases is null || aliases.Count == 0) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // The Alias: and Function: drives, not Get-Command: a name Get-Command does not know
            // sends it through module auto-discovery (~0.6s for a stock alias set), and a name
            // only a not-yet-loaded module defines is not this session's command anyway.
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var ps = System.Management.Automation.PowerShell.Create())
            {
                ps.Runspace = _runspace;
                ps.AddScript(
                    "param([string[]]$names) foreach ($n in $names) { " +
                    "if ((Test-Path -LiteralPath \"Alias:$n\") -or (Test-Path -LiteralPath \"Function:$n\")) { $n } }")
                    .AddArgument(aliases.Keys.ToArray());
                foreach (var found in ps.Invoke())
                    if (found?.BaseObject is string n) taken.Add(n);
            }
            var lookupMs = sw.ElapsedMilliseconds;

            var imported = new List<string>();
            var kept = new List<string>();
            var refused = new List<string>();
            foreach (var (name, value) in aliases.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                if (taken.Contains(name) || IsTranspilerCommand(name)) { kept.Add(name); continue; }

                // One at a time: ps-bash's alias builtin can fail on an alias's text (0.14 throws
                // on Ubuntu's stock `alert`, whose body holds `$([ $? = 0 ] ...)`), and one it
                // cannot read must not cost the user every other alias. The definition is bound
                // as an argument, never written into a script: it is the user's bash.
                try
                {
                    using var ps = System.Management.Automation.PowerShell.Create();
                    ps.Runspace = _runspace;
                    ps.AddCommand("Invoke-BashAlias").AddArgument($"{name}={value}");
                    ps.Invoke();
                    if (ps.HadErrors) { refused.Add(name); continue; }
                    imported.Add(name);
                }
                catch (Exception)
                {
                    refused.Add(name);
                }
            }
            ImportedShellAliases = imported;
            StageLogger?.Invoke(
                $"PowerShellHost '{Name}' imported {imported.Count} of {aliases.Count} aliases from the user's shell " +
                $"in {sw.ElapsedMilliseconds}ms (lookup={lookupMs})" +
                (kept.Count > 0 ? $"; kept this session's own {string.Join(", ", kept)}" : "") +
                (refused.Count > 0 ? $"; ps-bash could not define {string.Join(", ", refused)}" : ""));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ps-bash] shell aliases: {ex.Message}");
        }
    }

    /// <summary>Whether this session defined <c>bc</c> as bctl (BctlShortName); false where the host has its own bc.</summary>
    public bool DefinedBctlShortName { get; private set; }

    private void DefineBctlShortName(SessionEnvironment? sessionEnvironment)
    {
        try
        {
            Func<string, string?> resolve = sessionEnvironment is not null
                ? sessionEnvironment.ResolveExecutable
                : name => BctlShortName.FindOnPath(name, Environment.GetEnvironmentVariable("PATH"),
                    Environment.GetEnvironmentVariable("PATHEXT"), OperatingSystem.IsWindows());
            var taken = IsTranspilerCommand(BctlShortName.Name) || BctlShortName.DefinedIn(_runspace);
            if (BctlShortName.TargetFor(resolve, taken, Utilities.ServerImage.ToolDirectory) is not { } target) return;
            BctlShortName.Define(_runspace, target);
            DefinedBctlShortName = true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[beagleterm] bc short name: {ex.Message}");
        }
    }

    /// <summary>Whether ps-bash runs <paramref name="name"/> itself rather than as a program.</summary>
    private static bool IsTranspilerCommand(string name)
    {
        try
        {
            return !string.Equals(BashTranspiler.Transpile(name).Trim(), name, StringComparison.Ordinal);
        }
        catch
        {
            return true; // a word the transpiler cannot read as a command is not one to alias
        }
    }

    /// <summary>
    /// Which <c>.psbashrc</c> this host sourced: <c>host</c> (the machine's own ~/.psbashrc),
    /// <c>default</c> (the GUI's configured default, sent because the machine has none), or
    /// <c>none</c>. Set when the file is chosen, so an rc that then fails to parse or run still
    /// says which one it was — the errors are on the daemon's stderr.
    /// </summary>
    public string PsBashRcSource { get; private set; } = "none";

    /// <summary>
    /// Locates and sources <c>~/.psbashrc</c> into the runspace at startup. The file is
    /// bash (the same dialect ps-bash transpiles): comment/blank lines are dropped, the
    /// remainder is transpiled as one block via <see cref="BashTranspiler"/> and executed
    /// in the session runspace so its <c>export</c>s, functions, and aliases persist for the
    /// session. Faithful to ps-bash's interactive startup rc, minus the shell's in-process
    /// alias-expander (BeagleTerm resolves commands against the runspace via Get-Command, so
    /// runtime-registered rc state is picked up without a parallel expander table).
    ///
    /// Failure is never fatal: a missing file is a silent no-op; a bash syntax error or a
    /// runtime error is written to stderr and the session continues.
    ///
    /// <paramref name="defaultRcContent"/> is the configured fallback used when the target
    /// machine has no <c>~/.psbashrc</c> of its own (resolved on the GUI host and threaded in).
    /// The target's own file always wins; the default applies only in its absence.
    /// </summary>
    private void SourcePsBashRc(
        IReadOnlyDictionary<string, string>? environmentVariables, string? defaultRcContent)
    {
        // The rc is bash that transpiles to Invoke-Bash* calls; without the runtime module
        // those would all fail, so there is nothing useful to source. Skip cleanly.
        if (!_psBashModuleLoaded)
            return;

        // The target machine's own file always takes precedence; the configured default is
        // used only when this machine has no ~/.psbashrc.
        var rcPath = ResolvePsBashRcPath(environmentVariables);
        string content;
        string label;
        if (File.Exists(rcPath))
        {
            try
            {
                content = File.ReadAllText(rcPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ps-bash] ~/.psbashrc: {ex.Message}");
                return;
            }
            label = "~/.psbashrc";
            PsBashRcSource = "host";
        }
        else if (!string.IsNullOrEmpty(defaultRcContent))
        {
            content = defaultRcContent;
            label = "~/.psbashrc (default)";
            PsBashRcSource = "default";
        }
        else
        {
            return;
        }

        // Strip comment and blank lines, then transpile what remains as one bash block
        // (matches how ps-bash's startup rc is fed to the transpiler).
        var filtered = new System.Text.StringBuilder();
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            if (filtered.Length > 0)
                filtered.Append('\n');
            filtered.Append(line);
        }

        if (filtered.Length == 0)
            return;

        string pwshScript;
        try
        {
            // The rc is stable across sessions: ps-bash's on-disk cache (keyed by content hash and
            // the transpiler build) skips parse+emit on every later session, as its own shell does.
            pwshScript = SessionFolder.Rebase(TranspileCache.GetOrTranspileFile(filtered.ToString()));
        }
        catch (BashParseException ex)
        {
            // A syntax error in the rc must not stop the session from starting.
            Console.Error.WriteLine($"[ps-bash] {label}: syntax error: {ex.Message}");
            return;
        }

        if (string.IsNullOrWhiteSpace(pwshScript))
            return;

        // Its functions are the profile's: the help popup and the form say so instead of naming no source.
        CommandOrigin.RecordProfileFunctions(_runspace, PsBashRcSource == "host" ? rcPath : null, pwshScript);

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddScript(pwshScript);
            SetOperandsExpanded(true);
            try { ps.Invoke(); }
            finally { SetOperandsExpanded(false); }

            if (ps.HadErrors)
            {
                foreach (var error in ps.Streams.Error)
                    Console.Error.WriteLine($"[ps-bash] {label}: {error}");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ps-bash] {label}: {ex.Message}");
        }
    }

    /// <summary>
    /// Puts the smart cd's <c>cd</c> alias in front of ps-bash's (docs/features/smart-cd.md), when its functions were
    /// injected: after ps-bash's import, whose module alias would otherwise replace it, and before the user's rc, which
    /// may replace it in turn. ps-bash's own <c>cd</c> stays the plain cd it runs first.
    /// </summary>
    private void InstallSmartCd()
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddScript("if (Test-Path -LiteralPath Function:Install-BeagleSmartCd) { Install-BeagleSmartCd }");
            ps.Invoke();
            if (ps.HadErrors)
                foreach (var error in ps.Streams.Error) Console.Error.WriteLine($"[smart-cd] {error}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[smart-cd] {ex.Message}");
        }
    }

    private void InjectFunctions(string variableName, object service, string scriptFileName, string suiteName)
    {
        _runspace.SessionStateProxy.SetVariable(variableName, service);
        var script = LoadEmbeddedScript(scriptFileName);

        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddScript(script);
        ps.Invoke();

        if (ps.HadErrors)
        {
            foreach (var error in ps.Streams.Error)
            {
                Console.Error.WriteLine($"Error defining {suiteName} functions: {error}");
            }
        }
    }

    // The smart cd only stands in front of PowerShell's own cd, which stays as it is.
    private const string SmartCdScript = "SmartCdFunctions.ps1";

    /// <summary>
    /// In limited mode BeagleTerm's functions are not defined, and neither are the objects they work with. Their
    /// <paramref name="names"/> (ours, never a user's text) answer with the reason, instead of "not recognized".
    /// </summary>
    internal void Refuse(IEnumerable<string> names)
    {
        var why = "'" + LanguageLimit!.Replace("'", "''") + "'";
        var script = string.Concat(names.Select(name => $"function global:{name} {{ throw {why} }}\n"));
        if (script.Length == 0) return;

        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddScript(script);
        ps.Invoke();
        foreach (var error in ps.Streams.Error) Console.Error.WriteLine($"[limited mode] {error}");
    }

    /// <summary>The functions and aliases that one of our scripts defines.</summary>
    internal static IEnumerable<string> CommandNames(string script)
    {
        foreach (var part in System.Management.Automation.Language.Parser.ParseInput(script, out _, out _).FindAll(static _ => true, searchNestedScriptBlocks: false))
        {
            if (part is System.Management.Automation.Language.FunctionDefinitionAst function) yield return function.Name;
            // Set-Alias -Name x -Value y
            if (part is System.Management.Automation.Language.CommandAst { CommandElements: [_, System.Management.Automation.Language.CommandParameterAst { ParameterName: "Name" },
                    System.Management.Automation.Language.StringConstantExpressionAst alias, ..] } command && command.GetCommandName() == "Set-Alias")
                yield return alias.Value;
        }
    }

    private static string LoadEmbeddedScript(string scriptFileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = $"BeagleTerm.Core.PowerShell.Scripts.{scriptFileName}";

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"Embedded resource '{resourceName}' not found. Available: {string.Join(", ", assembly.GetManifestResourceNames())}");

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Redirects the PSReadLine history file. Set by tests so they never append to the developer's
    /// real history — the long-standing reason <c>ExecuteAsync_AddsToHistory</c> fails locally.
    /// </summary>
    public const string HistoryFileOverrideEnvVar = "BEAGLE_HISTORY_FILE";

    /// <summary>
    /// Get the PSReadLine history file path (cross-platform)
    /// </summary>
    public static string GetHistoryFilePath(string? historyFilePath = null)
    {
        if (historyFilePath is not null)
            return historyFilePath;

        // BEAGLE_HISTORY_FILE, else the 'history' path setting.
        if (Utilities.BeagleTermPaths.HistoryFile(Utilities.PathSettings.Current) is { } configured)
            return configured;

        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "Microsoft", "Windows", "PowerShell", "PSReadLine", "ConsoleHost_history.txt");
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".local", "share", "powershell", "PSReadLine", "ConsoleHost_history.txt");
        }
    }

    /// <summary>
    /// Read the last <paramref name="maxEntries"/> commands from the PSReadLine history file.
    /// Entries are joined back across PSReadLine's continuation format (every line of a multi-line
    /// command but the last ends with a backtick), so one command is one entry. Reads only the
    /// file's tail and caches by length/mtime — see <see cref="HistoryFileReader"/>; the returned
    /// list is shared and read-only.
    /// </summary>
    public static IReadOnlyList<string> ReadHistoryFile(int maxEntries = 1000, string? historyFilePath = null)
    {
        var historyPath = GetHistoryFilePath(historyFilePath);

        try
        {
            return HistoryFileReader.Read(historyPath, maxEntries);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to read history file: {ex.Message}");
            return [];
        }
    }

    // Mirrors PSReadLine's default AddToHistoryHandler sensitive-word list: a command carrying
    // one of these is never written to the history file. The daemon appends directly, bypassing
    // PSReadLine, so without this check its filter never runs.
    private static readonly string[] SensitiveCommandPatterns =
        ["password", "asplaintext", "token", "apikey", "secret", "credential"];

    /// <summary>True when a command matches PSReadLine's sensitive-word list (never persisted).</summary>
    public static bool IsSensitiveCommand(string command)
    {
        foreach (var pattern in SensitiveCommandPatterns)
        {
            if (command.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Append a command to the PSReadLine history file. Sensitive commands are skipped (PSReadLine
    /// semantics), and multi-line commands are written in PSReadLine's continuation format — every
    /// line but the last ends with a backtick — so they read back as one entry.
    /// </summary>
    public static void AppendToHistoryFile(string command, string? historyFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(command) || IsSensitiveCommand(command))
            return;

        var historyPath = GetHistoryFilePath(historyFilePath);

        try
        {
            var directory = Path.GetDirectoryName(historyPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var entry = command
                .Replace("\r\n", "\n").Replace("\r", "\n")
                .Replace("\n", "`" + Environment.NewLine);
            File.AppendAllText(historyPath, entry + Environment.NewLine);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to append to history file: {ex.Message}");
        }
    }

    public void Dispose()
    {
        // Exactly once even under concurrent Dispose calls, which the plain _disposed flag below
        // does not guarantee: a double decrement would read as a host that was never built.
        if (Interlocked.Exchange(ref _counted, 0) == 1)
            PowerShellActivity.HostDisposed();

        if (_disposed) return;
        _disposed = true;

        _folder?.Release();
        _executionEngine.Cancel();

        if (!_remoteRunspace) ReleaseBackgroundJobs();
        _secrets?.Dispose();
        _shellVariables?.Dispose();
        try { _runspace.Close(); } catch { }
        _runspace.Dispose();
        // After the session runspace, so no command is still feeding the format renderer.
        try { _executionEngine.Dispose(); } catch { }
        DisposeOwnedServices();
    }

    /// <summary>
    /// Lets go of a remote runspace WITHOUT ending the session on the far side, where the transport
    /// can keep one (WSMan disconnected sessions): the remote shell stays up and a later connect can
    /// reattach to it by its instance id. True when the session was left running; false when it
    /// could not be (SSH, or a runspace that cannot disconnect), in which case it was closed.
    /// </summary>
    public bool ReleaseRemoteForReattach()
    {
        if (!_remoteRunspace) throw new InvalidOperationException("Not a remote runspace");
        if (Interlocked.Exchange(ref _counted, 0) == 1)
            PowerShellActivity.HostDisposed();
        if (_disposed) return false;
        _disposed = true;

        var kept = false;
        try
        {
            if (_runspace.RunspaceStateInfo.State == RunspaceState.Opened
                && _runspace.GetCapabilities().HasFlag(RunspaceCapability.SupportsDisconnect))
            {
                _runspace.Disconnect();
                kept = true;
            }
        }
        catch
        {
            kept = false;
        }

        if (!kept)
        {
            _executionEngine.Cancel();
            try { _runspace.Close(); } catch { }
            try { _runspace.Dispose(); } catch { }
        }
        // A disconnected runspace is deliberately not disposed: disposing closes the shell it left
        // running, which is the one thing this method exists not to do.
        try { _executionEngine.Dispose(); } catch { }
        return kept;
    }

    private static readonly TimeSpan BackgroundTeardownTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A bash <c>cmd &amp;</c> runs on a private RunspacePool held in a variable of this runspace, and
    /// disposing the runspace does not dispose an object one of its variables points at — so every
    /// session that ever backgrounded a command left a whole pool of runspaces (threads, imported
    /// modules) alive for the life of the daemon. Ask ps-bash to tear its job state down first
    /// (<c>Remove-BashBgState</c>), as ps-bash's own host does. Best effort and bounded: a runspace
    /// still busy with an abandoned command cannot take another pipeline and is disposed as before.
    /// </summary>
    private void ReleaseBackgroundJobs()
    {
        try
        {
            if (_runspace.RunspaceStateInfo.State != RunspaceState.Opened) return;
            if (_runspace.RunspaceAvailability != RunspaceAvailability.Available) return;
            // `$!` is set the first time anything is backgrounded; most sessions never do.
            // ps-bash never ran over there, and a remote SessionStateProxy read is itself a script.
            if (_remoteRunspace) return;
            if (_runspace.SessionStateProxy.GetVariable("BashBgLastPid") is null) return;

            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddScript("if (Get-Command Remove-BashBgState -ErrorAction SilentlyContinue) { Remove-BashBgState }");
            var pending = ps.BeginInvoke();
            if (!pending.AsyncWaitHandle.WaitOne(BackgroundTeardownTimeout))
            {
                try { ps.BeginStop(null, null); } catch { }
                return;
            }
            ps.EndInvoke(pending);
        }
        catch
        {
            // Teardown is advisory: never let it mask the runspace disposal that follows.
        }
    }
}
