using System.ComponentModel;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Reflection;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.RemoteTerminals;

/// <summary>
/// Terminals over a PowerShell remoting session of their own (WinRM). The session gets the source of
/// <c>Target/RemoteTerminal.cs</c> as text and compiles it; nothing is installed on the other computer.
///
/// <para>PowerShell 7 is asked for first: it compiles in memory. Windows PowerShell 5.1 runs Windows' own compiler, which works
/// with files in the user's temp folder there, so the user is asked before (<see cref="RemoteTerminalRefusedException.CompileNotAgreed"/>).
/// The files get a folder of their own (<see cref="FolderPrefix"/>), removed as soon as they are compiled; what a crash leaves
/// is removed by the next connect. A refusal by either one is final: no other way is tried.</para>
///
/// <para>A session of its own, because a session runs one command at a time and the user's commands have theirs. Every request
/// is a short command without open input: closing a session whose command still has its input open ends this whole process
/// (measured; the SDK throws in a native callback).</para>
/// </summary>
internal sealed class WsmanTarget : IRemoteTarget
{
    /// <summary>The endpoint that <c>Enable-PSRemoting</c> in PowerShell 7 registers.</summary>
    internal const string PowerShell7Endpoint = "PowerShell.7";

    /// <summary>The folder in the temp folder there: this, the process id and its start time.</summary>
    internal const string FolderPrefix = "BeagleTerm-remote-terminal-";

    private const string EventSource = "BeagleTerm.RemoteTerminal";

    private const string ProbeScript =
        "[pscustomobject]@{ Version = \"$($PSVersionTable.PSVersion)\"; BuildVersion = \"$($PSVersionTable.BuildVersion)\"; " +
        "OS = $PSVersionTable.OS; Language = \"$($ExecutionContext.SessionState.LanguageMode)\" }";

    // The event sink is its own small type: it alone needs PowerShell's assembly, and naming references changes the defaults in PowerShell 7.
    // The compiler of 5.1 names its files itself: eight characters and a known ending, and the linker's CSC*.TMP and RES*.tmp.
    // A newer .NET Framework puts them one folder deeper, in one with a name of eight characters.
    // A folder with anything else in it is not touched at all, nor one of a running process, nor a link to another place: it is
    // looked at again right before, so that nothing put in its place meanwhile is emptied.
    internal const string ClearScript = """
            param($folder)
            try {
                $folder.Refresh()
                if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
                $deeper = @(); $files = @()
                foreach ($item in $folder.GetFileSystemInfos()) {
                    if ($item -is [IO.FileInfo]) { $files += $item; continue }
                    if ($item.Name -notmatch '^[a-z0-9_-]{8}$' -or $item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
                    $deeper += $item; $files += $item.GetFileSystemInfos()
                }
                foreach ($file in $files) {
                    if ($file -isnot [IO.FileInfo] -or $file.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
                    if ($file.Name -notmatch '^([a-z0-9_-]{8}\.(0\.cs|cmdline|out|err|dll|pdb|tmp)|(CSC|RES)[0-9A-F]+\.tmp)$') { return }
                }
                foreach ($file in $files) { $file.Delete() }
                foreach ($empty in $deeper) { $empty.Delete() }
                $folder.Delete()
            } catch { }
        """;

    // A file that something there still holds, as a virus scanner does right after it was written, is tried again for up to 3 s.
    private const string SetupScript = """
        param($terminal, $source, $prefix)
        $clear = {
        """ + "\n" + ClearScript + "\n" + """
        }
        $tmp = $env:TMP; $temp = $env:TEMP; $own = $null
        try {
            foreach ($left in ([IO.DirectoryInfo][IO.Path]::GetTempPath()).GetDirectories("$prefix*")) {
                if ($left.Name.Substring($prefix.Length) -notmatch '^(\d{1,9})-(\d{1,19})$') { continue }
                $number, $started = $Matches[1], $Matches[2]
                $runs = Get-Process -Id $number -ErrorAction SilentlyContinue
                if ($runs -and (-not $runs.StartTime -or "$($runs.StartTime.ToUniversalTime().Ticks)" -eq $started)) { continue }
                & $clear $left
            }
            if ($PSVersionTable.PSVersion.Major -lt 6 -and -not ('BeagleRemoteTerminalEvents1' -as [type])) {
                $me = Get-Process -Id $PID
                $own = [IO.Directory]::CreateDirectory([IO.Path]::Combine([IO.Path]::GetTempPath(), "$prefix$PID-$($me.StartTime.ToUniversalTime().Ticks)"))
                $env:TMP = $own.FullName; $env:TEMP = $own.FullName
            }
            if (-not ('BeagleRemoteTerminal1' -as [type])) { Add-Type -ErrorAction Stop -TypeDefinition $terminal }
            if (-not ('BeagleRemoteTerminalEvents1' -as [type])) {
                Add-Type -ErrorAction Stop -ReferencedAssemblies ([psobject].Assembly.Location) -TypeDefinition 'using System; using System.Management.Automation; public static class BeagleRemoteTerminalEvents1 { public static Action<string, string> To(PSEventManager events, string source) { return delegate(string id, string record) { events.GenerateEvent(source, null, new object[] { id, record }, null, true, false); }; } }'
            }
            if (-not (Get-EventSubscriber -SourceIdentifier $source -ErrorAction SilentlyContinue)) { Register-EngineEvent -SourceIdentifier $source -Forward }
            'ready'
        } catch { "$($_.FullyQualifiedErrorId)" }
        finally {
            if ($own) {
                $env:TMP = $tmp; $env:TEMP = $temp
                for ($try = 0; $try -lt 12; $try++) {
                    & $clear $own
                    $own.Refresh()
                    if (-not $own.Exists) { break }
                    Start-Sleep -Milliseconds 250
                }
            }
        }
        """;

    // A Windows error comes back as its number: its words are then this computer's, in its user's language.
    private const string StartScript = """
        param($id, $command, $folder, $cols, $rows)
        try { [BeagleRemoteTerminal1]::Start($id, $command, $folder, $cols, $rows) }
        catch {
            $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }
            if ($e -is [ComponentModel.Win32Exception]) { "!$($e.NativeErrorCode)" } else { "!$($e.HResult)" }
        }
        """;

    private const string SendScript =
        "param($id, $from, $taken, $source) [BeagleRemoteTerminal1]::Send($id, $from, $taken, [BeagleRemoteTerminalEvents1]::To([runspace]::DefaultRunspace.Events, $source))";

    private readonly RemoteSignIn _signIn;
    private PSCredential? _signedInWith;
    private readonly bool _mayCompile;
    private readonly EventSubscriptionTracker _tracker = new(m => ServerLog.Log(m, "remote-host"));
    private PsRemoteTransportConfig _config;
    private Runspace? _runspace;
    private IDisposable? _events;

    /// <param name="mayCompile">Whether the user agreed to what Windows PowerShell 5.1 does there.</param>
    public WsmanTarget(PsRemoteTransportConfig config, PSCredential? credential, bool mayCompile)
    {
        _mayCompile = mayCompile;
        _config = config with { SessionInstanceId = null };
        _signIn = new RemoteSignIn(credential);
    }

    public Action<string, string>? Output { private get; set; }

    public bool SignInWith(PSCredential? credential) => _signIn.Give(credential);

    public bool IsOpen => _runspace?.RunspaceStateInfo.State == RunspaceState.Opened;

    private static string Source { get; } = ReadSource();

    private static string ReadSource()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("RemoteTerminal.cs")
            ?? throw new InvalidOperationException("RemoteTerminal.cs is not in this program");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async Task<RemoteTargetInfo> OpenAsync(CancellationToken ct)
    {
        if (PsRemoteTerminalBlock.For(_config, languageMode: null, commandsOnly: false, windowsBuild: null) is { } known) throw Refused(known);
        _signedInWith = _signIn.Current;
        _runspace = await OpenSessionAsync(_signedInWith, ct).ConfigureAwait(false);
        PSObject? found = null;
        try { found = (await RunAsync(ProbeScript, ct).ConfigureAwait(false)).FirstOrDefault(); }
        catch (RuntimeException) { /* an endpoint that runs listed commands only */ }
        string? Read(string name) => found?.Properties[name]?.Value?.ToString() is { Length: > 0 } v ? v : null;
        var build = PsRemoteTerminalBlock.WindowsBuild(Read("BuildVersion"), Read("OS"));
        if (PsRemoteTerminalBlock.For(_config, Read("Language"), commandsOnly: found is null || Read("Language") == "NoLanguage", build) is { } block)
            throw Refused(block);
        if (!_mayCompile && WritesFiles(Read("Version")))
            throw new RemoteTerminalRefusedException(RemoteTerminalRefusedException.CompileNotAgreed, CompileQuestion(_config.ComputerLabel));
        await PrepareAsync(ct).ConfigureAwait(false);
        return new RemoteTargetInfo(Read("Version"), build, PsRemoteIdleLimit.Of(_runspace, _config)?.GrantedSeconds);
    }

    /// <summary>
    /// The endpoint the user named, or PowerShell 7's and, only where that is not there, the one every Windows has. A sign-in that
    /// was refused is not tried a second time: that could lock the account.
    /// </summary>
    private async Task<Runspace> OpenSessionAsync(PSCredential? credential, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_config.ConfigurationName)) return await PsRemoteConnector.OpenAsync(_config, credential, ct).ConfigureAwait(false);
        var seven = _config with { ConfigurationName = PowerShell7Endpoint };
        try
        {
            var runspace = await PsRemoteConnector.OpenAsync(seven, credential, ct).ConfigureAwait(false);
            _config = seven; // it is also found again there
            return runspace;
        }
        // Unknown: a Windows in another language says in its own words that the endpoint is missing.
        catch (PsRemoteException ex) when ((ex.Reason is PsRemoteFailure.EndpointUnavailable or PsRemoteFailure.Unknown) && !IsBlocked(ex.Detail))
        {
            return await PsRemoteConnector.OpenAsync(_config, credential, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The endpoint is there, and its host process was not let start: a rule may forbid it, so no other way is tried.</summary>
    internal static bool IsBlocked(string? detail) => detail?.Contains("could not launch a host process", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether compiling writes files there: Windows PowerShell does. A version that is not known counts as one.</summary>
    internal static bool WritesFiles(string? psVersion) =>
        !int.TryParse(psVersion?.Split('.')[0], CultureInfo.InvariantCulture, out var major) || major < 6;

    internal static string CompileQuestion(string host) =>
        $"{host} has no PowerShell 7 for remoting, so a terminal there needs a small helper: Windows' own compiler makes it in your " +
        $"temp folder on {host}, and BeagleTerm removes the files afterwards. Nothing is installed. A security program on {host} may report it. " +
        "Without it there is no terminal there; ordinary commands go on working.";

    private static RemoteTerminalRefusedException Refused(PsRemoteTerminalBlock block) => new(block.Obstacle.ToString(), block.Sentence);

    /// <summary>Compiles what is needed there, once per session, and listens. Harmless a second time.</summary>
    private async Task PrepareAsync(CancellationToken ct)
    {
        var events = _runspace!.Events.ReceivedEvents;
        _events?.Dispose();
        _events = _tracker.Track(() => events.PSEventReceived += OnEvent, () => events.PSEventReceived -= OnEvent);
        var said = One(await RunAsync(SetupScript, ct, Source, EventSource, FolderPrefix).ConfigureAwait(false))?.ToString();
        if (said == "ready") return;
        ServerLog.Log($"remote-terminal: the setup was refused: {said}", "remote-host");
        var virus = said?.Contains("Malicious", StringComparison.OrdinalIgnoreCase) == true;
        throw new RemoteTerminalRefusedException(RemoteTerminalRefusedException.CompileRefused,
            $"{_config.HostLabel} refused the part of BeagleTerm that a terminal needs there. BeagleTerm sends it as source and PowerShell " +
            "compiles it in the session; nothing is installed. " +
            (virus
                ? $"The virus protection on {_config.HostLabel} blocked it. "
                : $"An app control rule or the virus protection on {_config.HostLabel}, both set by its administrator, may forbid that. ") +
            $"Ordinary commands go on working. For a terminal, connect to {_config.HostLabel} over SSH, or ask its administrator.");
    }

    private void OnEvent(object? sender, PSEventArgs e)
    {
        // Nothing may come out of here: an exception on this thread breaks the session.
        try
        {
            if (e.SourceIdentifier == EventSource && e.SourceArgs is [var id, var record]) Output?.Invoke($"{id}", $"{record}");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"remote-terminal: an event could not be taken: {ex.GetType().Name}", "remote-host");
        }
    }

    public async Task<bool> ReattachAsync(CancellationToken ct)
    {
        while (true)
        {
            var credential = _signIn.Current;
            try { return await ReattachAsync(credential, ct).ConfigureAwait(false); }
            catch (PsRemoteException ex) when (ex.Reason == PsRemoteFailure.AuthFailed && _signIn.Refused(credential)) { }
        }
    }

    private async Task<bool> ReattachAsync(PSCredential? credential, CancellationToken ct)
    {
        var runspace = _runspace!;
        var state = runspace.RunspaceStateInfo.State;
        try
        {
            // A request was never answered, though the session looks open: leave it and come back.
            if (state == RunspaceState.Opened) await Task.Run(runspace.Disconnect, ct).WaitAsync(ct).ConfigureAwait(false);
            // This one signs in with what it was made with, so a new password needs a new one.
            if ((state is RunspaceState.Opened or RunspaceState.Disconnected) && ReferenceEquals(credential, _signedInWith))
            {
                await Task.Run(runspace.Connect, ct).WaitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                var (again, running) = await PsRemoteConnector.ReattachAsync(_config, credential, runspace.InstanceId, ct).ConfigureAwait(false);
                (_runspace, _signedInWith) = (again, credential);
                if (running is not null) await EndCutOffAsync(running, ct).ConfigureAwait(false);
                // One that is only disconnected is left alone: closing it could end the session that was just picked up.
                if (runspace.RunspaceStateInfo.State is RunspaceState.Broken or RunspaceState.Closed) runspace.Dispose();
            }
        }
        catch (PsRemoteException ex) when (ex.Reason == PsRemoteFailure.SessionNotFound)
        {
            return false;
        }
        catch (Exception ex) when (ex is not (PsRemoteException or OperationCanceledException or TimeoutException))
        {
            throw PsRemoteConnector.Classify(ex, _config, credential);
        }
        await PrepareAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The request that was running when the connection broke has the session's one place until it is taken up and ends.</summary>
    private static async Task EndCutOffAsync(System.Management.Automation.PowerShell running, CancellationToken ct)
    {
        using (running)
        {
            try { await Task.Factory.FromAsync(running.ConnectAsync(), running.EndInvoke).WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is RuntimeException or InvalidOperationException) { /* its answer is of no use: the request is made again */ }
        }
    }

    // ── the requests ──

    public async Task<int> StartAsync(string id, string commandLine, string? folder, int cols, int rows, CancellationToken ct)
    {
        var answer = One(await RunAsync(StartScript, ct, id, commandLine, folder, cols, rows).ConfigureAwait(false));
        if (answer is int pid) return pid;
        var said = answer?.ToString() is ['!', .. var number] && int.TryParse(number, CultureInfo.InvariantCulture, out var code)
            ? new Win32Exception(code).Message
            : "no reason was given";
        throw new RemoteTerminalRefusedException("StartFailed", $"{_config.HostLabel} could not start the program: {said}");
    }

    public async Task<bool> SendFromAsync(string id, long offset, long taken, CancellationToken ct) =>
        One(await RunAsync(SendScript, ct, id, offset, taken, EventSource).ConfigureAwait(false)) is true;

    public async Task<long> InputAsync(string id, long number, byte[] data, CancellationToken ct) =>
        One(await RunAsync("param($id, $number, $data) [BeagleRemoteTerminal1]::Input($id, $number, $data)", ct, id, number,
            Convert.ToBase64String(data)).ConfigureAwait(false)) is long taken
            ? taken
            : throw new InvalidDataException("an input was not answered");

    public async Task<IReadOnlyList<string>> HeardAsync(IReadOnlyList<(string Id, long Taken)> terminals, CancellationToken ct)
    {
        var said = string.Join(' ', terminals.Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.Id}:{t.Taken}")));
        var unknown = One(await RunAsync("param($said) [BeagleRemoteTerminal1]::Heard($said)", ct, said).ConfigureAwait(false));
        return unknown is string ids ? ids.Split(' ', StringSplitOptions.RemoveEmptyEntries) : throw new InvalidDataException("no answer");
    }

    public Task ResizeAsync(string id, int cols, int rows, CancellationToken ct) =>
        RunAsync("param($id, $cols, $rows) [BeagleRemoteTerminal1]::Resize($id, $cols, $rows)", ct, id, cols, rows);

    public Task KillAsync(string id, CancellationToken ct) => RunAsync("param($id) [BeagleRemoteTerminal1]::Kill($id)", ct, id);

    public Task ForgetAsync(string id, CancellationToken ct) => RunAsync("param($id) [BeagleRemoteTerminal1]::Forget($id)", ct, id);

    private static object? One(PSDataCollection<PSObject> answer) => answer.LastOrDefault()?.BaseObject;

    private async Task<PSDataCollection<PSObject>> RunAsync(string script, CancellationToken ct, params object?[] arguments)
    {
        var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddScript(script);
        foreach (var argument in arguments) ps.AddArgument(argument);
        var running = ps.InvokeAsync();
        // Disposed when it is over, also when nobody waits for it any more.
        _ = running.ContinueWith(static (_, p) => ((System.Management.Automation.PowerShell)p!).Dispose(), ps,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return await running.WaitAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _tracker.Dispose();
        if (_runspace is not { } runspace) return;
        // Ends the session there, and every program in it. One that does not answer is left to its own time limit.
        try { await Task.Run(runspace.Dispose).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) { ServerLog.Log($"remote-terminal: the session was not closed: {ex.GetType().Name}", "remote-host"); }
    }
}
