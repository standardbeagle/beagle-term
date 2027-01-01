using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.Policy;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.PowerShell.Xray;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Encapsulates PowerShell command execution, output conversion, result tracking,
/// and runspace-interactive utilities (CWD, environment variables, children).
/// </summary>
internal sealed class PowerShellExecutionEngine : IDisposable
{
    private readonly Runspace _runspace;
    private readonly IObjectTypeConverter[] _converters;

    private System.Management.Automation.PowerShell? _currentPipeline;
    private CancellationTokenSource? _currentCts;
    private readonly object _lock = new();

    private readonly ScreenObjectStore _screenObjects = new();
    // The live objects behind the last commands' rows, for $sel and cell edits (ResultObjectIndex).
    private readonly ResultObjectIndex _resultIndex = new();
    private readonly Queue<ObjectData[]> _resultHistory = new();
    private readonly object _historyLock = new();
    private long _resultHistoryBytes;
    private const int MaxHistoryEntries = 10;

    /// <summary>
    /// Total estimated bytes retained across every entry in <c>$__History</c>. The entry count
    /// alone is not a memory bound: ten entries each holding the window's full byte budget would
    /// still pin tens of megabytes for ten commands.
    /// </summary>
    private const long MaxHistoryBytes = 8L * 1024 * 1024;

    private volatile string _cachedCwd;

    // Owns its own runspace, built on the first format record ever seen (see the class).
    private readonly FormatRecordRenderer _formatRenderer = new();

    // A runspace on another machine: it has no SessionStateProxy, and the result variables below
    // ($__LastResult, $__Screen …) hold THIS process's ObjectData, which means nothing over there.
    private readonly bool _remoteRunspace;

    public PowerShellExecutionEngine(Runspace runspace, IObjectTypeConverter[] converters, string initialCwd,
        bool remoteRunspace = false)
    {
        _runspace = runspace ?? throw new ArgumentNullException(nameof(runspace));
        _converters = converters ?? throw new ArgumentNullException(nameof(converters));
        _cachedCwd = initialCwd ?? throw new ArgumentNullException(nameof(initialCwd));
        _remoteRunspace = remoteRunspace;
    }

    /// <summary>
    /// Set (to the host's label) for a remote endpoint that runs commands only — a JEA endpoint in
    /// NoLanguage mode, or one that refused the identity probe's script. Nothing sent to it is then a
    /// script: a typed line is parsed here and sent as AddCommand / AddParameter / AddArgument
    /// (<see cref="BeagleTerm.PowerShell.Remoting.PsRemoteCommandLine"/>), and reads that need a script
    /// answer empty instead of asking.
    /// </summary>
    public string? CommandsOnlyFor { get; set; }

    public async Task ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default,
        System.Management.Automation.PowerShell? adopt = null,
        Action<XrayReport>? onXray = null,
        Func<CancellationToken, IDisposable>? beginTurn = null,
        bool listingRows = false)
    {
        var effectiveCommand = command;
        string? explained = null;
        _resultIndex.BeginCommand();

        // X-ray: the line is rewritten so the real run records each stage (PipelineXrayPlan). A local runspace
        // only — a remote one has no tap cmdlet and no recorder to hand one — and never for an adopted command
        // (it is already running) or a commands-only endpoint (it would refuse the tap as a script).
        PipelineXrayPlan? xrayPlan = null;
        XrayRecorder? recorder = null;
        if (onXray is not null && adopt is null && !_remoteRunspace && CommandsOnlyFor is null)
        {
            try
            {
                xrayPlan = PipelineXrayPlan.TryCreate(command, IsPowerShellCommand);
                if (xrayPlan is not null)
                {
                    recorder = new XrayRecorder(xrayPlan.StageTexts.Count, TryConvertToObjectData);
                    _runspace.SessionStateProxy.SetVariable(XrayTapCommand.RecorderVariable, recorder);
                    effectiveCommand = xrayPlan.Instrumented;
                }
            }
            catch (Exception ex)
            {
                // An X-ray that cannot be set up costs the X-ray, never the command.
                Console.Error.WriteLine($"[xray] not captured: {ex.GetType().Name}: {ex.Message}");
                xrayPlan = null;
                recorder = null;
                effectiveCommand = command;
            }
        }
        var lastStage = (xrayPlan?.StageTexts.Count ?? 0) - 1;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The command's turn (its prompts' answerer), under the token Cancel() fires.
        using var turn = beginTurn?.Invoke(linkedCts.Token);

        lock (_lock)
        {
            _currentCts = linkedCts;
            if (adopt is not null)
            {
                // A command already running on the remote server (a disconnected session this
                // process reattached to): its output is collected from here on, not started anew.
                _currentPipeline = adopt;
            }
            else
            {
                _currentPipeline = System.Management.Automation.PowerShell.Create();
                _currentPipeline.Runspace = _runspace;
            }
        }

        try
        {
            if (adopt is null)
            {
                // A commands-only endpoint (JEA: NoLanguage) refuses every script, AddScript of a bare
                // "Get-Date" included: the line goes over as plain invocations, or is refused here.
                if (CommandsOnlyFor is { } hostLabel)
                    BeagleTerm.PowerShell.Remoting.PsRemoteCommandLine.AddTo(_currentPipeline, effectiveCommand, hostLabel);
                else
                    _currentPipeline.AddScript(effectiveCommand);
            }

            var outputCollection = new PSDataCollection<PSObject>();

            var lastObjects = new ResultObjectWindow();
            var collectLock = new object();
            PSObject? lastPSObject = null;
            ObjectData? lastWidget = null;

            outputCollection.DataAdded += (sender, e) =>
            {
                var collection = (PSDataCollection<PSObject>)sender!;
                var item = collection[e.Index];

                // Stream and release. The collection would otherwise retain every PSObject the
                // pipeline produced until it is disposed, a third copy of a large result behind
                // collectedObjectData and the runspace's $__LastObjects.
                collection.RemoveAt(e.Index);

                lock (collectLock)
                {
                    lastPSObject = item;
                }

                var objectData = ProcessOutput(item, onOutput, onObject, listingRows);
                // The last stage's output is the command's own: the X-ray records it here, sharing the row (and so
                // its id) the client was sent.
                if (recorder is not null && (item is null || !FormatRecordRenderer.IsFormatRecord(item)))
                    recorder.Record(lastStage, item, objectData);
                if (objectData is null)
                    return;

                lastObjects.Add(objectData);

                if (objectData.Widget != null)
                {
                    // Widgets belong to $__Screen as they are produced; retaining them only in the
                    // result window would silently drop ones the window later evicts.
                    _screenObjects.Add(objectData);
                    lock (collectLock)
                    {
                        lastWidget = objectData;
                    }
                }
            };

            _currentPipeline.Streams.Error.DataAdded += (sender, e) =>
            {
                var collection = (PSDataCollection<ErrorRecord>)sender!;
                var error = collection[e.Index];
                // Release after delivery; the stream would otherwise hold every record until disposal.
                collection.RemoveAt(e.Index);
                // A refusal by a rule is said in plain words, once per command: a loop over blocked scripts is one cause.
                var why = PowerShellBlock.Explain(error);
                onError(why is null || why == explained ? FormatError(error) : $"{FormatError(error)}\n{why}");
                explained = why ?? explained;
            };

            _currentPipeline.Streams.Warning.DataAdded += (sender, e) =>
            {
                var collection = (PSDataCollection<WarningRecord>)sender!;
                var warning = collection[e.Index];
                // Release after delivery; the stream would otherwise hold every record until disposal.
                collection.RemoveAt(e.Index);
                onOutput(new OutputBlock
                {
                    Content = warning.Message,
                    Stream = OutputStream.Warning
                });
            };

            _currentPipeline.Streams.Verbose.DataAdded += (sender, e) =>
            {
                var collection = (PSDataCollection<VerboseRecord>)sender!;
                var verbose = collection[e.Index];
                // Release after delivery; the stream would otherwise hold every record until disposal.
                collection.RemoveAt(e.Index);
                onOutput(new OutputBlock
                {
                    Content = verbose.Message,
                    Stream = OutputStream.Verbose
                });
            };

            _currentPipeline.Streams.Debug.DataAdded += (sender, e) =>
            {
                var collection = (PSDataCollection<DebugRecord>)sender!;
                var debug = collection[e.Index];
                // Release after delivery; the stream would otherwise hold every record until disposal.
                collection.RemoveAt(e.Index);
                onOutput(new OutputBlock
                {
                    Content = debug.Message,
                    Stream = OutputStream.Debug
                });
            };

            _currentPipeline.Streams.Information.DataAdded += (sender, e) =>
            {
                var collection = (PSDataCollection<InformationRecord>)sender!;
                var info = collection[e.Index];
                // Release after delivery; the stream would otherwise hold every record until disposal.
                collection.RemoveAt(e.Index);
                onOutput(new OutputBlock
                {
                    Content = info.MessageData?.ToString() ?? "",
                    Stream = OutputStream.Information
                });
            };

            var pipeline = _currentPipeline;
            var asyncResult = adopt is not null
                ? pipeline.ConnectAsync(outputCollection, null, null)
                : pipeline.BeginInvoke<PSObject, PSObject>(null, outputCollection);

            try
            {
                // Completion is AWAITED, not polled. This used to check IsCompleted every 50 ms —
                // a ~62 ms tick on Windows — so every command, `$null` included, took at least one
                // tick, and every command queued behind it started that much later. FromAsync
                // waits on the async result's handle and resumes the moment the pipeline ends.
                var completion = _remoteRunspace
                    ? RemoteCompletionAsync(pipeline, asyncResult)
                    : Task.Factory.FromAsync(asyncResult, pipeline.EndInvoke);

                // Cancellation asks the pipeline to stop and then waits for it to have stopped, as
                // Stop() did. BeginStop, not Stop: the callback runs on whichever thread cancels
                // (Cancel() holds _lock), and a synchronous Stop there would block it until the
                // pipeline unwound.
                using (linkedCts.Token.Register(
                    static p => { try { ((System.Management.Automation.PowerShell)p!).BeginStop(null, null); } catch { } },
                    pipeline))
                {
                    try
                    {
                        await completion.ConfigureAwait(false);
                    }
                    catch (PipelineStoppedException) when (linkedCts.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(linkedCts.Token);
                    }
                }

                // A stop that landed as the pipeline was finishing can end it without the
                // exception; it was still cancelled, and the caller must hear so.
                if (linkedCts.IsCancellationRequested
                    && pipeline.InvocationStateInfo.State == PSInvocationState.Stopped)
                {
                    throw new OperationCanceledException(linkedCts.Token);
                }

                // The engine ran a pipeline end to end: readiness evidence (see PowerShellActivity),
                // so the daemon's health probe need not open a runspace of its own to prove it.
                PowerShellActivity.PipelineCompleted();
            }
            finally
            {
                // On every exit, not just success: a cancelled or failed command must not take
                // what Format-* had produced with it. Rows are rendered as they arrive, so this
                // only completes a sequence the command left open — Out-String renders one cut
                // off before its GroupEnd/FormatEnd as the rows that did arrive.
                _formatRenderer.EndCommand();
            }

            UpdateResultVariables(lastPSObject, lastObjects, lastWidget);
        }
        finally
        {
            if (recorder is not null && xrayPlan is not null)
            {
                // A failed or cancelled command still reports what it emitted before it stopped.
                try
                {
                    _runspace.SessionStateProxy.SetVariable(XrayTapCommand.RecorderVariable, null);
                    onXray!(recorder.Build(xrayPlan.StageTexts, xrayPlan.Captured));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[xray] report failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            lock (_lock)
            {
                _currentPipeline?.Dispose();
                _currentPipeline = null;
                _currentCts = null;
            }

            RefreshCachedCwd();
        }
    }

    /// <summary>The live objects behind recent rows (for <c>$sel</c> and cell edits).</summary>
    public ResultObjectIndex ResultObjects => _resultIndex;

    /// <summary>
    /// Whether <paramref name="name"/> runs PowerShell (a cmdlet, function, filter or script — through an alias
    /// too) rather than a native program. Called before the pipeline starts, while the runspace is idle.
    /// </summary>
    private bool IsPowerShellCommand(string name)
    {
        CommandInfo? info;
        try
        {
            info = _runspace.SessionStateProxy.InvokeCommand.GetCommand(name, CommandTypes.All);
        }
        catch
        {
            return false;
        }
        for (var hops = 0; info is AliasInfo alias && hops < 8; hops++)
            info = alias.ResolvedCommand;
        return info is CmdletInfo or FunctionInfo or ExternalScriptInfo;
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _currentCts?.Cancel();
        }
    }

    /// <summary>
    /// A remote command ends when its pipeline reaches a FINAL state. A WSMan pipeline whose
    /// connection dropped is <see cref="PSInvocationState.Disconnected"/> — still running on the
    /// server, its output buffered there — and must not be reported finished: once the runspace
    /// reconnects, <see cref="ResumeDisconnected"/> picks it up and its output continues into the
    /// same block. Waiting on the async result alone cannot tell those apart.
    /// </summary>
    private static Task RemoteCompletionAsync(System.Management.Automation.PowerShell pipeline, IAsyncResult asyncResult)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(PSInvocationStateInfo info)
        {
            switch (info.State)
            {
                case PSInvocationState.Completed:
                    done.TrySetResult();
                    break;
                case PSInvocationState.Stopped:
                    done.TrySetException(new PipelineStoppedException());
                    break;
                case PSInvocationState.Failed:
                    done.TrySetException(info.Reason ?? new RuntimeException("The remote command failed"));
                    break;
            }
        }
        EventHandler<PSInvocationStateChangedEventArgs> onState = (_, e) => Check(e.InvocationStateInfo);
        var tracker = new BeagleTerm.Utilities.EventSubscriptionTracker();
        tracker.Track(
            () => pipeline.InvocationStateChanged += onState,
            () => pipeline.InvocationStateChanged -= onState);
        // A pipeline that finished before the handler was attached raised nothing to it.
        Check(pipeline.InvocationStateInfo);
        return done.Task.ContinueWith(t =>
        {
            tracker.Dispose();
            // Surface what EndInvoke would (a terminating error); a completed pipeline returns at once.
            if (t.IsCompletedSuccessfully && asyncResult.IsCompleted)
            {
                try { pipeline.EndInvoke(asyncResult); } catch (InvalidOperationException) { }
            }
            return t;
        }, TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// Re-attaches the running command to its pipeline after the remote runspace reconnected: its
    /// buffered and further output arrives through the same handlers, into the same block. True
    /// when a disconnected command was resumed.
    /// </summary>
    public bool ResumeDisconnected()
    {
        System.Management.Automation.PowerShell? pipeline;
        lock (_lock) pipeline = _currentPipeline;
        if (pipeline is null || pipeline.InvocationStateInfo.State != PSInvocationState.Disconnected)
            return false;
        pipeline.ConnectAsync();
        return true;
    }

    public void Dispose() => _formatRenderer.Dispose();

    public string GetCurrentDirectory() => _cachedCwd;

    /// <summary>
    /// Changes the runspace's directory. Returns null on success, else why it did not move.
    /// <c>-LiteralPath</c>: <c>-Path</c> reads <c>[project]</c> as a wildcard set and silently
    /// fails to enter a directory that exists.
    /// </summary>
    public string? SetCurrentDirectory(string path)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Set-Location").AddParameter("LiteralPath", path);
            ps.Invoke();
            if (ps.HadErrors)
                return ps.Streams.Error.FirstOrDefault()?.Exception?.Message ?? "the directory could not be entered";
            RefreshCachedCwd();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Why the last read of the runspace's location failed, or null when it succeeded. While it is set,
    /// <see cref="GetCurrentDirectory"/> is the last directory that WAS read, which the session may have
    /// left: whoever holds the runspace reads again (<see cref="RereadLocation"/>) before relying on it.
    /// </summary>
    public string? LocationReadFailure => _locationReadFailure;

    private volatile string? _locationReadFailure;

    /// <summary>Test seam: runs at the top of every read of the location, so a test can make one fail.</summary>
    internal Action? BeforeLocationReadForTest { get; set; }

    /// <summary>Reads the runspace's location again. Only while no pipeline runs on it.</summary>
    public void RereadLocation() => RefreshCachedCwd();

    private void RefreshCachedCwd()
    {
        try
        {
            BeforeLocationReadForTest?.Invoke();
            var cwd = _remoteRunspace ? ReadLocationByPipeline() : _runspace.SessionStateProxy.Path.CurrentLocation?.Path;
            if (string.IsNullOrEmpty(cwd))
            {
                _locationReadFailure = "the runspace named no location";
                return;
            }
            _cachedCwd = cwd;
            _locationReadFailure = null;
        }
        catch (Exception ex)
        {
            _locationReadFailure = $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// A remote runspace has no SessionStateProxy, so its location is a pipeline of its own. A local one is
    /// read without: a second pipeline after every command could collide, or run a <c>Get-Location</c> the
    /// user had redefined, and both left the old directory in place.
    /// </summary>
    private string? ReadLocationByPipeline()
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = _runspace;
        ps.AddCommand("Get-Location");
        // A remote PathInfo arrives deserialized: a property bag whose base object does not
        // print as the path, so read Path when it is there.
        var first = ps.Invoke().FirstOrDefault();
        return (first?.Properties["Path"]?.Value ?? first?.BaseObject)?.ToString();
    }

    public IReadOnlyDictionary<string, ObjectData> GetScreenObjects()
    {
        return _screenObjects.Snapshot();
    }

    public void ClearScreen()
    {
        _screenObjects.Clear();
        if (!_remoteRunspace)
            _runspace.SessionStateProxy.SetVariable("__Screen", new Dictionary<string, ObjectData>());
    }

    /// <param name="listingRows">File rows without the members no listing shows (<see cref="ListingRows"/>).</param>
    public List<ObjectData> GetChildren(string directoryPath, bool listingRows = false)
    {
        var results = new List<ObjectData>();

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            // Literal: -Path reads the brackets of a folder such as app/[id] as a wildcard.
            ps.AddCommand("Get-ChildItem")
              .AddParameter("LiteralPath", directoryPath)
              .AddParameter("Force");

            var output = ps.Invoke();

            // A file's Mode is a script property: it can be read only on a thread that has the runspace.
            using var _ = new DefaultRunspaceScope(_runspace);
            foreach (var item in output)
            {
                var objectData = ConvertToObjectData(item, _converters, listingRows);
                if (objectData != null)
                {
                    results.Add(objectData);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to get children for {directoryPath}: {ex.Message}");
        }

        return results;
    }

    /// <summary>
    /// Every member of the object behind a row, for its info panel: the live object while it is retained, else the file or
    /// folder at <paramref name="path"/> read again (the row aged out, or was replayed from the transcript). Null when
    /// neither is there. Like any read, only while nothing else runs on the runspace.
    /// </summary>
    public ObjectData? GetRowDetails(string rowId, string? path)
    {
        if (!_resultIndex.TryGet(rowId, out var item))
        {
            if (string.IsNullOrEmpty(path)) return null;
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Get-Item")
              .AddParameter("LiteralPath", path)
              .AddParameter("Force")
              .AddParameter("ErrorAction", ActionPreference.SilentlyContinue);
            try { item = ps.Invoke().FirstOrDefault(); }
            catch (RuntimeException) { return null; } // a drive that is gone, a path that is none
            // The path is the client's word: it names a file or folder, not an item of another provider (Env:, Cert:).
            if (item?.BaseObject is not FileSystemInfo) return null;
        }
        using var _ = new DefaultRunspaceScope(_runspace);
        return TryConvertToObjectData(item);
    }

    public Dictionary<string, string> GetEnvironmentVariables()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // That read is a script; a commands-only endpoint would refuse it. Its environment is not ours to show.
        if (CommandsOnlyFor is not null) return result;

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddScript("Get-ChildItem Env: | ForEach-Object { @{ Name = $_.Name; Value = $_.Value } }");

            var output = ps.Invoke();

            foreach (var item in output)
            {
                if (item.BaseObject is System.Collections.Hashtable ht)
                {
                    var name = ht["Name"]?.ToString();
                    var value = ht["Value"]?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(name))
                    {
                        result[name] = value;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to get environment variables: {ex.Message}");
        }

        return result;
    }

    public bool SetEnvironmentVariable(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Set-Item")
              .AddParameter("Path", $"Env:{name}")
              .AddParameter("Value", value);

            ps.Invoke();
            // NOTE: do not call Environment.SetEnvironmentVariable here. The Env: provider
            // write above already reflects into this runspace, and an extra explicit
            // process-global write only widens the shared-process env leak surface. The
            // shared daemon isolates per-session env via SessionManagerInstance's overlay
            // (which does not route writes through this method at all).
            return !ps.HadErrors;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to set environment variable {name}: {ex.Message}");
            return false;
        }
    }

    public bool DeleteEnvironmentVariable(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Remove-Item")
              .AddParameter("Path", $"Env:{name}")
              .AddParameter("ErrorAction", "SilentlyContinue");

            ps.Invoke();
            // NOTE: no explicit Environment.SetEnvironmentVariable(name, null) — see
            // SetEnvironmentVariable. The Remove-Item Env: above already clears it for this
            // runspace; per-session isolation is owned by SessionManagerInstance's overlay.
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to delete environment variable {name}: {ex.Message}");
            return false;
        }
    }

    private void UpdateResultVariables(PSObject? lastPSObject, ResultObjectWindow lastObjects, ObjectData? lastWidget)
    {
        // The widget registry stays this host's own (GetScreenObjects); the variables are a local
        // runspace's view of it and cannot be set over there.
        if (_remoteRunspace) return;

        var proxy = _runspace.SessionStateProxy;

        proxy.SetVariable("__LastResult", lastPSObject?.BaseObject);

        var objectDataArray = lastObjects.Snapshot();
        proxy.SetVariable("__LastObjects", objectDataArray);

        proxy.SetVariable("__LastWidget", lastWidget);
        proxy.SetVariable("__Screen", _screenObjects.Snapshot());

        if (objectDataArray.Length == 0)
            return;

        lock (_historyLock)
        {
            _resultHistory.Enqueue(objectDataArray);
            _resultHistoryBytes += ResultObjectWindow.EstimateSize(objectDataArray);

            while (_resultHistory.Count > 1 &&
                   (_resultHistory.Count > MaxHistoryEntries || _resultHistoryBytes > MaxHistoryBytes))
            {
                var evicted = _resultHistory.Dequeue();
                _resultHistoryBytes -= ResultObjectWindow.EstimateSize(evicted);
            }

            proxy.SetVariable("__History", _resultHistory.ToArray());
        }
    }

    private ObjectData? ProcessOutput(PSObject? psObject, Action<OutputBlock> onOutput, Action<ObjectData> onObject, bool listingRows)
    {
        // A `$null` pipeline element (`$null`, `Write-Output $null`, or the very common
        // `... | ForEach-Object { $_.SomeNullableProp }`) arrives as a null entry in
        // PSDataCollection<PSObject>. PowerShell renders nothing for it, so emit nothing.
        //
        // This guard has to be here, not just inside TryConvertToObjectData: the caller is
        // the outputCollection.DataAdded handler, and an exception thrown from it tears down
        // output processing for the REST of the pipeline — `@(1, $null, 3)` used to render
        // `1`, then an NRE, and silently drop the `3`.
        if (psObject is null)
            return null;

        // Format-* records are an instruction stream for an Out-* cmdlet — rendered as objects
        // they surface as bare "FormatEntryData"/"GroupStartData" rows. They go to the
        // renderer's own Out-String as they arrive, so a row is on screen while the command
        // that produced it is still running (this runspace cannot render: it is running it).
        if (FormatRecordRenderer.IsFormatRecord(psObject))
        {
            _formatRenderer.Add(psObject, onOutput);
            return null;
        }

        // Anything else must land AFTER the table that preceded it. A sequence ends itself at
        // FormatEndData, so this is a no-op unless one was left open.
        _formatRenderer.Flush();

        var objectData = ConvertToObjectData(psObject, _converters, listingRows);
        if (objectData != null)
        {
            _resultIndex.Add(objectData.Id, psObject);
            onObject(objectData);
            return objectData;
        }

        var text = psObject.ToString();
        if (!string.IsNullOrEmpty(text))
        {
            onOutput(new OutputBlock
            {
                Content = text,
                Stream = OutputStream.Stdout
            });
        }

        return null;
    }

    private ObjectData? TryConvertToObjectData(PSObject? psObject) => ConvertToObjectData(psObject, _converters);

    /// <summary>
    /// The conversion behind every <c>sm.object</c>: the first converter that claims the object,
    /// else the built-in FileInfo / DirectoryInfo / Process / generic-property-bag shapes; null for
    /// a scalar or a property-less object (those render as text). Static so its output can be
    /// pinned without a runspace-backed engine (<c>ObjectConversionGoldenTests</c>).
    /// </summary>
    /// <param name="listingRow">A local file or folder is read without the members no listing shows
    /// (<see cref="ListingRows"/>); any other object is converted whole.</param>
    internal static ObjectData? ConvertToObjectData(PSObject? psObject, IObjectTypeConverter[] converters, bool listingRow = false)
    {
        if (psObject is null)
            return null;

        var baseObject = psObject.BaseObject;

        foreach (var converter in converters)
        {
            var result = converter.TryConvert(psObject);
            if (result != null)
                return result;
        }

        var (kind, displayName, path, isExpandable, actions) = baseObject switch
        {
            System.IO.FileInfo fi => (ObjectKind.FileInfo, fi.Name, fi.FullName, false,
                ObjectTypeConverterHelpers.FileActionsFor(fi.FullName)),
            System.IO.DirectoryInfo di => (ObjectKind.DirectoryInfo, di.Name, di.FullName, true,
                ObjectTypeConverterHelpers.DirectoryActions),
            System.Diagnostics.Process p => (ObjectKind.Process, $"{p.ProcessName} ({p.Id})", null as string, false,
                new List<ObjectAction>(ProcessActionTemplate)),
            // Built below, once the object is known to BE one: most pipeline output is strings,
            // and every one of them used to allocate this list on its way to the text path.
            _ => (ObjectKind.Generic, null as string, null as string, false, null as List<ObjectAction>)
        };

        // A remote runspace (psremote://) hands back DESERIALIZED objects: property bags whose
        // first type name is "Deserialized.<type>". They are the same processes and files, and
        // render as the same tables; their row actions run in that remote session (Stop-Process
        // -Id is the remote process). File actions are left off: they open a path through the
        // session's file capability, which is this daemon's filesystem, not the remote host's.
        var deserialized = kind == ObjectKind.Generic ? DeserializedKind(psObject) : null;
        if (deserialized is { } dk)
        {
            kind = dk;
            actions = dk == ObjectKind.Process ? new List<ObjectAction>(ProcessActionTemplate) : [];
        }

        // The gettable members are walked ONCE. The generic path used to walk them twice — once
        // (through a LINQ chain, capped at 50) only to ask "is there at least one?", then again
        // to read them — and every walk of PSObject.Properties materializes its members.
        Dictionary<string, object?> props;
        var partial = false;
        var isFile = baseObject is FileSystemInfo;
        var members = ObjectTypeConverterHelpers.RentPropertyBuffer();
        try
        {
            if (kind == ObjectKind.Generic)
            {
                var typeName = psObject.TypeNames.FirstOrDefault() ?? baseObject.GetType().FullName ?? "Object";

                if (baseObject is string or ValueType)
                {
                    return null;
                }

                ObjectTypeConverterHelpers.CollectGettableProperties(psObject, members);

                // Render anything with at least one property as an object. A single-property
                // object used to fall through to the text path, where PSObject.ToString() cannot
                // stringify nested objects and silently produced `@{outer=}` — the nested value
                // was invisible even though it was reachable via `$o.outer.inner`. PowerShell
                // itself renders a one-column table here, so matching that loses nothing.
                if (members.Count < 1)
                {
                    return null;
                }

                // Before any value is read, as it always was: a ScriptProperty getter can have
                // side effects, and ToString() saw the object before they ran.
                displayName = psObject.ToString();
                if (string.IsNullOrWhiteSpace(displayName) || displayName == typeName)
                {
                    displayName = typeName.Split('.').Last();
                }
            }
            else
            {
                ObjectTypeConverterHelpers.CollectGettableProperties(psObject, members);
                // Before they are read: reading them is what a listing of thousands of files spent its time on.
                partial = listingRow && isFile && ListingRows.LeaveOut(members, actions ?? []);
            }

            props = ObjectTypeConverterHelpers.ReadProperties(members, isFile ? psObject : null);
        }
        finally
        {
            ObjectTypeConverterHelpers.ReturnPropertyBuffer(members);
        }

        actions ??= [];

        // PSObject.ToString() renders a nested PSObject as nothing, leaving an empty value
        // slot (`@{outer=}`) that hides the value from the row label entirely. props has
        // already been converted and does handle nesting, so rebuild the summary from it.
        // For a genuinely null property this produces the same `@{a=}` PowerShell shows.
        if (kind == ObjectKind.Generic && displayName is not null && HasEmptyValueSlot(displayName))
        {
            displayName = "@{" + string.Join("; ", props.Select(p => $"{p.Key}={FormatSummaryValue(p.Value)}")) + "}";
        }

        var (columns, columnValues) = deserialized is not null
            ? GetDeserializedColumns(kind, props)
            : baseObject is PSCustomObject
                ? GetScriptObjectColumns(props)
                : GetTableColumns(baseObject, kind);
        if (deserialized is not null)
        {
            displayName = kind == ObjectKind.Process
                ? $"{FormatSummaryValue(props.GetValueOrDefault("ProcessName"))} ({FormatSummaryValue(props.GetValueOrDefault("Id"))})"
                : FormatSummaryValue(props.GetValueOrDefault("Name"));
        }

        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = psObject.TypeNames.FirstOrDefault() ?? baseObject.GetType().FullName ?? "Object",
            DisplayName = displayName ?? baseObject.ToString() ?? "Object",
            Kind = kind,
            Properties = props,
            Path = path,
            IsExpandable = isExpandable,
            Columns = columns,
            ColumnValues = columnValues,
            Actions = actions,
            Partial = partial ? true : null
        };
    }

    /// <summary>
    /// True when a PSObject.ToString() summary contains a key with no value — `@{a=}` or
    /// `@{a=; b=2}`. That is the signature of a value PSObject.ToString() could not render.
    /// </summary>
    /// <remarks>
    /// Exactly the old <c>Regex.IsMatch(summary, "=(?=[;}])")</c> — an '=' directly followed by
    /// ';' or '}' — as two ordinal scans, so a row label costs no regex-cache lookup or match.
    /// </remarks>
    private static bool HasEmptyValueSlot(string summary) =>
        summary.Contains("=;", StringComparison.Ordinal) || summary.Contains("=}", StringComparison.Ordinal);

    private static readonly ObjectAction[] ProcessActionTemplate =
    [
        new() { Icon = "⏹", Label = "Stop", Title = "Stop process",
            ActionType = "execute", Value = "Stop-Process -Id", Arguments = ["Id"] }
    ];

    // Column sets shared by every row of a kind: the ColumnDef records are immutable and shared;
    // each row gets its own List (see ObjectTypeConverterHelpers' action templates for why).
    private static readonly ColumnDef[] FileSystemColumns =
    [
        new ColumnDef { Name = "Mode", Label = "Mode", Width = 6 },
        new ColumnDef { Name = "LastWriteTime", Label = "LastWriteTime", Width = 22 },
        new ColumnDef { Name = "Length", Label = "Length", Align = ColumnAlign.Right, Width = 12 },
        new ColumnDef { Name = "Name", Label = "Name" }
    ];

    private static readonly ColumnDef[] ProcessColumns =
    [
        new ColumnDef { Name = "Id", Label = "Id", Align = ColumnAlign.Right, Width = 8 },
        new ColumnDef { Name = "CPU", Label = "CPU(s)", Align = ColumnAlign.Right, Width = 10 },
        new ColumnDef { Name = "ProcessName", Label = "ProcessName" }
    ];

    // What a script's own object shows as columns; the row's details list every property in full.
    private const int MaxScriptObjectColumns = 16;
    private const int MaxScriptObjectCellChars = 500;

    /// <summary>
    /// The columns of an object a script made (<c>[pscustomobject]@{ … }</c>, <c>Select-Object Name, Id</c>): its
    /// properties, in the order they were given. Without columns a result has no grid, no styled view and no selection.
    /// </summary>
    private static (List<ColumnDef> columns, List<string> values) GetScriptObjectColumns(Dictionary<string, object?> props)
    {
        var count = Math.Min(props.Count, MaxScriptObjectColumns);
        var columns = new List<ColumnDef>(count);
        var values = new List<string>(count);
        foreach (var (name, value) in props)
        {
            if (columns.Count == count) break;
            var isNumber = value is int or long or double or float or decimal;
            columns.Add(new ColumnDef { Name = name, Label = name, Align = isNumber ? ColumnAlign.Right : ColumnAlign.Left });
            var text = FormatSummaryValue(value);
            values.Add(text.Length > MaxScriptObjectCellChars ? text[..MaxScriptObjectCellChars] + "…" : text);
        }
        return (columns, values);
    }

    private static string FormatSummaryValue(object? value) => value switch
    {
        null => "",
        System.Collections.IEnumerable e when value is not string =>
            string.Join(", ", e.Cast<object?>().Select(v => v?.ToString() ?? "")),
        _ => value.ToString() ?? ""
    };

    private const string DeserializedPrefix = "Deserialized.";

    /// <summary>The built-in kind a deserialized (remote) object stands for, or null.</summary>
    internal static ObjectKind? DeserializedKind(PSObject psObject)
    {
        var first = psObject.TypeNames.Count > 0 ? psObject.TypeNames[0] : null;
        if (first is null || !first.StartsWith(DeserializedPrefix, StringComparison.Ordinal)) return null;
        return first[DeserializedPrefix.Length..] switch
        {
            "System.Diagnostics.Process" => ObjectKind.Process,
            "System.IO.FileInfo" => ObjectKind.FileInfo,
            "System.IO.DirectoryInfo" => ObjectKind.DirectoryInfo,
            _ => null,
        };
    }

    /// <summary>The same columns as a live object of the kind, read from its serialized properties.</summary>
    private static (List<ColumnDef> columns, List<string> values) GetDeserializedColumns(
        ObjectKind kind, Dictionary<string, object?> props)
    {
        string Read(string name) => FormatSummaryValue(props.GetValueOrDefault(name));
        // ReadProperties has already turned a DateTime into its round-trip string; read it back.
        string Time(string name) => props.GetValueOrDefault(name) switch
        {
            DateTime t => t.ToString("M/d/yyyy h:mm tt"),
            string s when DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var t) => t.ToString("M/d/yyyy h:mm tt"),
            _ => Read(name),
        };
        return kind switch
        {
            ObjectKind.Process => (new List<ColumnDef>(ProcessColumns),
                [Read("Id"), props.GetValueOrDefault("CPU") is double cpu ? cpu.ToString("F2") : Read("CPU"), Read("ProcessName")]),
            ObjectKind.FileInfo => (new List<ColumnDef>(FileSystemColumns),
                [Read("Mode"), Time("LastWriteTime"), props.GetValueOrDefault("Length") is long len ? len.ToString("N0") : Read("Length"), Read("Name")]),
            ObjectKind.DirectoryInfo => (new List<ColumnDef>(FileSystemColumns),
                [Read("Mode"), Time("LastWriteTime"), "", Read("Name")]),
            _ => ([], []),
        };
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(object obj, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.FileInfo when obj is System.IO.FileInfo fi => (
                new List<ColumnDef>(FileSystemColumns),
                [
                    GetFileMode(fi),
                    fi.LastWriteTime.ToString("M/d/yyyy h:mm tt"),
                    fi.Length.ToString("N0"),
                    fi.Name
                ]
            ),
            ObjectKind.DirectoryInfo when obj is System.IO.DirectoryInfo di => (
                new List<ColumnDef>(FileSystemColumns),
                [
                    GetDirectoryMode(di),
                    di.LastWriteTime.ToString("M/d/yyyy h:mm tt"),
                    "",
                    di.Name
                ]
            ),
            ObjectKind.Process when obj is System.Diagnostics.Process p => (
                new List<ColumnDef>(ProcessColumns),
                [
                    p.Id.ToString(),
                    TryGetCpu(p),
                    p.ProcessName
                ]
            ),
            _ => ([], [])
        };
    }

    private static string GetFileMode(System.IO.FileInfo fi) => FormatMode(fi.Attributes, directory: false);

    private static string GetDirectoryMode(System.IO.DirectoryInfo di) => FormatMode(di.Attributes, directory: true);

    /// <summary>
    /// The six-character Mode column (<c>darhsl</c>). One string, written in place — it was a
    /// char[] plus a string per row. A directory's first slot is 'd' whatever its attributes say.
    /// </summary>
    private static string FormatMode(FileAttributes a, bool directory) =>
        string.Create(6, (a, directory), static (span, s) =>
        {
            var (attrs, dir) = s;
            span[0] = dir || (attrs & FileAttributes.Directory) != 0 ? 'd' : '-';
            span[1] = (attrs & FileAttributes.Archive) != 0 ? 'a' : '-';
            span[2] = (attrs & FileAttributes.ReadOnly) != 0 ? 'r' : '-';
            span[3] = (attrs & FileAttributes.Hidden) != 0 ? 'h' : '-';
            span[4] = (attrs & FileAttributes.System) != 0 ? 's' : '-';
            span[5] = (attrs & FileAttributes.ReparsePoint) != 0 ? 'l' : '-';
        });

    private static string TryGetCpu(System.Diagnostics.Process p)
    {
        try
        {
            return p.TotalProcessorTime.TotalSeconds.ToString("F2");
        }
        catch
        {
            return "-";
        }
    }

    private static string FormatError(ErrorRecord error)
    {
        var message = error.Exception?.Message ?? error.ToString();
        if (error.InvocationInfo != null)
        {
            var line = error.InvocationInfo.ScriptLineNumber;
            var pos = error.InvocationInfo.OffsetInLine;
            if (line > 0)
            {
                message = $"Line {line}, Position {pos}: {message}";
            }
        }
        return message;
    }
}
