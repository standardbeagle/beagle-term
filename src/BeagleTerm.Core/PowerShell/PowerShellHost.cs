using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Text;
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
    private readonly PowerShellExecutionEngine _executionEngine;
    private readonly PowerShellCompletionEngine _completionEngine;
    private bool _disposed;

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
            return;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEMP")))
            return;

        // Path.GetTempPath() is TMPDIR when set, else /tmp — exactly the mapping the transpiled
        // path needs, since Invoke-Bash* normalizes the backslash to the host separator.
        var temp = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, '/');
        Environment.SetEnvironmentVariable("TEMP", temp.Length == 0 ? "/" : temp);
    }

    // PsBash module path (extracted once per process, shared across all runspaces)
    private static readonly Lazy<string?> _psBashModulePath = new(() =>
    {
        try
        {
            return ModuleExtractor.ExtractEmbedded();
        }
        catch
        {
            return null;
        }
    });

    public string Id { get; }
    public string Name { get; }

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

    /// <summary>Extraction and import halves of the psbashModule stage, for the timing line.</summary>
    private long LastPsBashExtractMs;
    private long LastPsBashImportMs;

    public PowerShellHost(
        string? name = null,
        BeagleJobManager? jobManager = null,
        IObjectTypeConverter[]? converters = null,
        IReadOnlyList<ServiceRegistration>? services = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        bool noPsBashProfile = false,
        string? defaultPsBashRcContent = null)
    {
        Id = Guid.NewGuid().ToString();
        Name = name ?? $"Session-{Id[..8]}";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        long mark = 0;
        long Split()
        {
            var now = sw.ElapsedMilliseconds;
            var delta = now - mark;
            mark = now;
            return delta;
        }

        var iss = InitialSessionState.CreateDefault();
        var issMs = Split();

        // Set up proper PSModulePath so PowerShellGet and other modules are available
        var modulePaths = GetDefaultModulePaths();
        iss.EnvironmentVariables.Add(new SessionStateVariableEntry(
            "PSModulePath",
            string.Join(Path.PathSeparator, modulePaths),
            "Module search paths"));

        // Inject caller-provided environment variables (PATH, EDITOR, etc.)
        if (environmentVariables != null)
        {
            foreach (var (key, value) in environmentVariables)
                iss.EnvironmentVariables.Add(new SessionStateVariableEntry(key, value, null));
        }

        // The host owns the registered services from here on: a service that holds a socket or a
        // DB connection (ApiService, DbService) must go down with the runspace that held it, and
        // a constructor that throws gives the caller no instance to dispose them through.
        _ownedServices = services?.Select(s => s.Service).OfType<IDisposable>().ToArray() ?? [];

        try
        {
            _runspace = RunspaceFactory.CreateRunspace(iss);
            _runspace.Open();
        }
        catch
        {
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

        // Set initial location to user's home directory -- Directory.GetCurrentDirectory()
        // returns the .NET process CWD (e.g. C:\Windows on Windows) which is not useful.
        var initialPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddCommand("Set-Location").AddParameter("Path", initialPath);
        ps.Invoke();

        var setLocationMs = Split();

        _executionEngine = new PowerShellExecutionEngine(_runspace, converters ?? [], initialPath);
        _completionEngine = new PowerShellCompletionEngine(_runspace, new OutputTypeRegistry());
        var enginesMs = Split();

        // Bypass the execution policy (Windows only) BEFORE importing any module so the
        // script/format files PsBash ships (Format.ps1xml, the embedded runtime module)
        // load instead of being silently skipped under a default "Restricted" policy.
        // Previously this ran inside ImportPsBashModule — i.e. AFTER LoadPsBash — so the
        // gallery module's format data failed to load on a fresh Windows host.
        EnsureExecutionPolicyBypass();
        var policyMs = Split();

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
            InjectFunctions("__BeagleJobManager", jobManager, "JobFunctions.ps1", "job");
        }

        // Inject caller-provided services and their PS functions
        if (services != null)
        {
            foreach (var svc in services)
                InjectFunctions(svc.VariableName, svc.Service, svc.ScriptFile, svc.Category);
        }

        // Import the PsBash runtime module so transpiled commands can call
        // Invoke-BashGrep, Invoke-BashHead, etc. Silently skipped if extraction fails.
        var injectMs = Split();

        ImportPsBashModule();
        var psbashMs = Split();

        // Source ~/.psbashrc (bash, transpiled) into the runspace so the user's
        // aliases, functions, and exported env are available — mirrors ps-bash's
        // interactive-shell startup rc. MUST run after ImportPsBashModule so the
        // Invoke-Bash* functions the rc transpiles to already exist. For a remote
        // SSH/WSL session this PowerShellHost runs inside the SessionServer on the
        // remote host, so it reads that host's ~/.psbashrc — tmux-architecture correct.
        if (!noPsBashProfile)
            SourcePsBashRc(environmentVariables, defaultPsBashRcContent);
        var rcMs = Split();

        StageLogger?.Invoke(
            $"PowerShellHost '{Name}' constructed in {sw.ElapsedMilliseconds}ms " +
            $"(iss={issMs} runspaceOpen={openMs} setLocation={setLocationMs} engines={enginesMs} " +
            $"policy={policyMs} inject={injectMs} " +
            $"psbashModule={psbashMs}[extract={LastPsBashExtractMs} import={LastPsBashImportMs}] " +
            $"psbashrc={rcMs})");
        }
        catch
        {
            try { _runspace.Close(); } catch { }
            _runspace.Dispose();
            DisposeOwnedServices();
            throw;
        }
    }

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
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.ExecuteAsync(command, onOutput, onObject, onError, cancellationToken);
    }

    /// <summary>
    /// Cancel the currently executing command
    /// </summary>
    public void Cancel()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _executionEngine.Cancel();
    }

    /// <summary>
    /// Get the current working directory (returns cached value, safe to call during pipeline execution).
    /// </summary>
    public string GetCurrentDirectory() => _executionEngine.GetCurrentDirectory();

    /// <summary>
    /// Set the current working directory. Used to sync CWD from the client
    /// when the remote host's directory may have drifted (e.g., after a PTY session).
    /// Must only be called when no pipeline is running.
    /// </summary>
    public void SetCurrentDirectory(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _executionEngine.SetCurrentDirectory(path);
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
    /// Checks whether the cursor is at a trailing-pipe position.
    /// </summary>
    internal static bool IsAtPipePosition(string input, int cursorPosition)
        => PowerShellCompletionEngine.IsAtPipePosition(input, cursorPosition);

    /// <summary>
    /// Get children of a directory path
    /// </summary>
    public List<ObjectData> GetChildren(string directoryPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _executionEngine.GetChildren(directoryPath);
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
        return _runspace.SessionStateProxy.GetVariable(name);
    }

    /// <summary>
    /// Set a PowerShell variable value by name
    /// </summary>
    public void SetVariable(string name, object? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _runspace.SessionStateProxy.SetVariable(name, value);
    }

    /// <summary>
    /// Get the underlying runspace for advanced operations
    /// </summary>
    public Runspace GetRunspace() => _runspace;

    /// <summary>
    /// Attempt to transpile a command as bash, checking that the PsBash runtime
    /// module is available. Returns the transpiled PowerShell string if the
    /// transpiler produced a genuine transformation, or null if the module isn't
    /// loaded, the input is not valid bash, or the transpiler only passed through.
    /// </summary>
    public string? TryTranspileBash(string command)
    {
        if (!_psBashModuleLoaded)
        {
            if (_psBashLoadError != null)
                Console.Error.WriteLine($"[ps-bash] Transpilation skipped: {_psBashLoadError}");
            return null;
        }

        return TranspileBashStatic(command);
    }

    /// <summary>
    /// Pure transpilation without runtime module check. Used by callers that
    /// do not have access to an instance (e.g., static test helpers).
    /// </summary>
    public static string? TranspileBashStatic(string command)
    {
        try
        {
            var result = BashTranspiler.Transpile(command);

            if (result != null && result.Contains("Invoke-Bash", StringComparison.Ordinal))
                return result;

            return null;
        }
        catch (BashParseException)
        {
            return null;
        }
    }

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

    /// <summary>
    /// Bypasses the PowerShell execution policy for this process so module imports that
    /// ship script/format files (PsBash's Format.ps1xml, the embedded runtime module)
    /// load cleanly under a default Windows "Restricted" policy. Must run BEFORE any
    /// Import-Module — otherwise the format data is silently skipped ("running scripts is
    /// disabled on this system"). Execution policy is a Windows-only concept; on
    /// Linux/macOS (WSL, SSH session servers) Set-ExecutionPolicy throws
    /// "Operation is not supported on this platform", so it is skipped there — those hosts
    /// don't gate execution on policy anyway.
    /// </summary>
    private void EnsureExecutionPolicyBypass()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            using var setPolicy = System.Management.Automation.PowerShell.Create();
            setPolicy.Runspace = _runspace;
            setPolicy.AddCommand("Set-ExecutionPolicy")
                .AddParameter("ExecutionPolicy", "Bypass")
                .AddParameter("Scope", "Process")
                .AddParameter("Force");
            setPolicy.Invoke();
        }
        catch (Exception ex)
        {
            // Non-fatal: modules with format data may render less richly, but commands run.
            Console.Error.WriteLine($"[ps-bash] Could not set execution-policy bypass: {ex.Message}");
        }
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

    private void ImportPsBashModule()
    {
        var esw = System.Diagnostics.Stopwatch.StartNew();
        var modulePath = _psBashModulePath.Value;
        var extractMs = esw.ElapsedMilliseconds;
        if (modulePath == null)
        {
            // Embedded extraction failed — fall back to a host-installed (PSGallery) module
            // so ps-bash commands still work where one happens to be present.
            _psBashLoadError = "PsBash runtime module extraction failed";
            LoadPsBash();
            _psBashModuleLoaded = false;
            return;
        }

        try
        {
            // Execution policy is already bypassed once, up front, by
            // EnsureExecutionPolicyBypass() in the constructor (Windows-only; a no-op on
            // Linux/macOS where the cmdlet is unsupported). Just import the runtime module.
            // Register the embedded PsBash.Cmdlets binary FIRST, by path. The psm1 decides whether
            // to load its companion dll with `Get-Command Invoke-BashBasename`, and that lookup
            // AUTOLOADS from PSModulePath: a user-installed PsBash.Cmdlets (a newer local build)
            // answered it, the embedded dll was never imported, and the user's cmdlets then failed
            // against this process's older PsBash.Transpiler ("Could not load type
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
            ps.AddCommand("Import-Module").AddParameter("Name", modulePath);
            ps.Invoke();
            _psBashModuleLoaded = true;

            // Split because these two are very differently shaped: extraction is a static Lazy
            // (~30ms, once per process) while the import is per-runspace and the single largest
            // cost in this constructor. Reporting them together hid which one to attack.
            LastPsBashExtractMs = extractMs;
            LastPsBashImportMs = esw.ElapsedMilliseconds - extractMs;
        }
        catch (Exception ex)
        {
            _psBashModuleLoaded = false;
            _psBashLoadError = ex.Message;
            Console.Error.WriteLine($"[ps-bash-runtime] Failed to import module: {ex.Message}");
        }
    }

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

        // Home resolution mirrors ps-bash: PSBASH_HOME overrides the real user profile so
        // the rc can be isolated (tests, sandboxes) without touching ~. Prefer the session's
        // injected environment over the process env — that keeps parallel sessions/tests from
        // racing on a shared process-level variable.
        string home;
        if (environmentVariables != null
            && environmentVariables.TryGetValue("PSBASH_HOME", out var injectedHome)
            && !string.IsNullOrEmpty(injectedHome))
        {
            home = injectedHome;
        }
        else
        {
            home = Environment.GetEnvironmentVariable("PSBASH_HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        // The target machine's own file always takes precedence; the configured default is
        // used only when this machine has no ~/.psbashrc.
        var rcPath = Path.Combine(home, ".psbashrc");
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
        }
        else if (!string.IsNullOrEmpty(defaultRcContent))
        {
            content = defaultRcContent;
            label = "~/.psbashrc (default)";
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
            pwshScript = BashTranspiler.Transpile(filtered.ToString());
        }
        catch (BashParseException ex)
        {
            // A syntax error in the rc must not stop the session from starting.
            Console.Error.WriteLine($"[ps-bash] {label}: syntax error: {ex.Message}");
            return;
        }

        if (string.IsNullOrWhiteSpace(pwshScript))
            return;

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddScript(pwshScript);
            ps.Invoke();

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

        var overridePath = Environment.GetEnvironmentVariable(HistoryFileOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(overridePath))
            return overridePath;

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
    /// Read command history from the PSReadLine history file. Entries are joined back across
    /// PSReadLine's continuation format (every line of a multi-line command but the last ends
    /// with a backtick), so one command is one entry.
    /// </summary>
    public static IReadOnlyList<string> ReadHistoryFile(int maxEntries = 1000, string? historyFilePath = null)
    {
        var historyPath = GetHistoryFilePath(historyFilePath);

        if (!File.Exists(historyPath))
        {
            return [];
        }

        try
        {
            var entries = new List<string>();
            var continuation = new StringBuilder();
            foreach (var line in File.ReadAllLines(historyPath))
            {
                if (line.EndsWith('`'))
                {
                    continuation.Append(line[..^1]).Append('\n');
                    continue;
                }
                continuation.Append(line);
                if (continuation.Length > 0 && !string.IsNullOrWhiteSpace(continuation.ToString()))
                    entries.Add(continuation.ToString());
                continuation.Clear();
            }
            if (continuation.Length > 0)
                entries.Add(continuation.ToString());

            return entries.TakeLast(maxEntries).ToList();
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
        if (_disposed) return;
        _disposed = true;

        _executionEngine.Cancel();

        try { _runspace.Close(); } catch { }
        _runspace.Dispose();
        DisposeOwnedServices();
    }
}
