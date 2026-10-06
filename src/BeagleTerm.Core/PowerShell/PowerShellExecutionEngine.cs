using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Encapsulates PowerShell command execution, output conversion, result tracking,
/// and runspace-interactive utilities (CWD, environment variables, children).
/// </summary>
internal sealed class PowerShellExecutionEngine
{
    private readonly Runspace _runspace;
    private readonly IObjectTypeConverter[] _converters;

    private System.Management.Automation.PowerShell? _currentPipeline;
    private CancellationTokenSource? _currentCts;
    private readonly object _lock = new();

    private readonly ScreenObjectStore _screenObjects = new();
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

    public PowerShellExecutionEngine(Runspace runspace, IObjectTypeConverter[] converters, string initialCwd)
    {
        _runspace = runspace ?? throw new ArgumentNullException(nameof(runspace));
        _converters = converters ?? throw new ArgumentNullException(nameof(converters));
        _cachedCwd = initialCwd ?? throw new ArgumentNullException(nameof(initialCwd));
    }

    public async Task ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default)
    {
        var effectiveCommand = command;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        lock (_lock)
        {
            _currentCts = linkedCts;
            _currentPipeline = System.Management.Automation.PowerShell.Create();
            _currentPipeline.Runspace = _runspace;
        }

        try
        {
            _currentPipeline.AddScript(effectiveCommand);

            var outputCollection = new PSDataCollection<PSObject>();

            var lastObjects = new ResultObjectWindow();
            var formatRecords = new List<PSObject>();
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

                var objectData = ProcessOutput(item, onOutput, onObject, collectLock, formatRecords);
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
                onError(FormatError(error));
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

            var asyncResult = _currentPipeline.BeginInvoke<PSObject, PSObject>(null, outputCollection);

            while (!asyncResult.IsCompleted)
            {
                if (linkedCts.Token.IsCancellationRequested)
                {
                    _currentPipeline.Stop();
                    throw new OperationCanceledException(linkedCts.Token);
                }
                await Task.Delay(50, CancellationToken.None);
            }

            _currentPipeline.EndInvoke(asyncResult);

            FlushFormatRecords(formatRecords, onOutput);

            UpdateResultVariables(lastPSObject, lastObjects, lastWidget);
        }
        finally
        {
            lock (_lock)
            {
                _currentPipeline?.Dispose();
                _currentPipeline = null;
                _currentCts = null;
            }

            RefreshCachedCwd();
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _currentCts?.Cancel();
        }
    }

    public string GetCurrentDirectory() => _cachedCwd;

    public void SetCurrentDirectory(string path)
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Set-Location").AddParameter("Path", path);
            ps.Invoke();
            if (!ps.HadErrors)
                _cachedCwd = path;
        }
        catch
        {
        }
    }

    private void RefreshCachedCwd()
    {
        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Get-Location");
            var result = ps.Invoke();
            var cwd = result.FirstOrDefault()?.BaseObject?.ToString();
            if (cwd != null)
                _cachedCwd = cwd;
        }
        catch
        {
        }
    }

    public IReadOnlyDictionary<string, ObjectData> GetScreenObjects()
    {
        return _screenObjects.Snapshot();
    }

    public void ClearScreen()
    {
        _screenObjects.Clear();
        _runspace.SessionStateProxy.SetVariable("__Screen", new Dictionary<string, ObjectData>());
    }

    public List<ObjectData> GetChildren(string directoryPath)
    {
        var results = new List<ObjectData>();

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Get-ChildItem")
              .AddParameter("Path", directoryPath)
              .AddParameter("Force");

            var output = ps.Invoke();

            foreach (var item in output)
            {
                var objectData = TryConvertToObjectData(item);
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

    public Dictionary<string, string> GetEnvironmentVariables()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>
    /// True for the internal records `Format-Table`/`Format-List`/`Format-Wide` emit
    /// (FormatStartData, GroupStartData, FormatEntryData, GroupEndData, FormatEndData).
    /// These are an instruction stream for an Out-* cmdlet, not user-facing data.
    /// </summary>
    private static bool IsFormatRecord(PSObject psObject) =>
        psObject.BaseObject?.GetType().Namespace == "Microsoft.PowerShell.Commands.Internal.Format";

    /// <summary>
    /// Renders buffered Format-* records through Out-String, which is the cmdlet that
    /// normally consumes them, and emits the result as a single text block.
    /// </summary>
    private void FlushFormatRecords(List<PSObject> formatRecords, Action<OutputBlock> onOutput)
    {
        if (formatRecords.Count == 0)
            return;

        try
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = _runspace;
            ps.AddCommand("Out-String");

            var input = new PSDataCollection<PSObject>(formatRecords);
            input.Complete();

            var text = string.Concat(ps.Invoke<string>(input)).TrimEnd('\r', '\n');
            if (!string.IsNullOrWhiteSpace(text))
            {
                onOutput(new OutputBlock { Content = text, Stream = OutputStream.Stdout });
            }
        }
        catch (Exception ex)
        {
            // Never let a formatting failure lose the user's output entirely.
            Console.Error.WriteLine($"Failed to render Format-* output: {ex.Message}");
            onOutput(new OutputBlock
            {
                Content = string.Join(Environment.NewLine, formatRecords.Select(r => r.ToString())),
                Stream = OutputStream.Stdout
            });
        }
        finally
        {
            formatRecords.Clear();
        }
    }

    private ObjectData? ProcessOutput(PSObject? psObject, Action<OutputBlock> onOutput, Action<ObjectData> onObject,
        object collectLock, List<PSObject> formatRecords)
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

        // Buffer Format-* records instead of rendering them as objects — on their own they
        // surface to the user as bare "FormatEntryData"/"GroupStartData" rows. They are
        // replayed through Out-String once the pipeline completes (FlushFormatRecords),
        // because they only mean anything as a complete Start/Entry/End sequence.
        if (IsFormatRecord(psObject))
        {
            lock (collectLock)
            {
                formatRecords.Add(psObject);
            }
            return null;
        }

        var objectData = TryConvertToObjectData(psObject);
        if (objectData != null)
        {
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

    private ObjectData? TryConvertToObjectData(PSObject? psObject)
    {
        if (psObject is null)
            return null;

        var baseObject = psObject.BaseObject;

        foreach (var converter in _converters)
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
                new List<ObjectAction>
                {
                    new() { Icon = "⏹", Label = "Stop", Title = "Stop process",
                        ActionType = "execute", Value = "Stop-Process -Id {Id}" }
                }),
            _ => (ObjectKind.Generic, null as string, null as string, false,
                new List<ObjectAction>())
        };

        if (kind == ObjectKind.Generic)
        {
            var typeName = psObject.TypeNames.FirstOrDefault() ?? baseObject.GetType().FullName ?? "Object";

            if (baseObject is string or ValueType)
            {
                return null;
            }

            var properties = psObject.Properties
                .Where(p => p.IsGettable && !p.Name.StartsWith("PS"))
                .Take(50)
                .ToList();

            // Render anything with at least one property as an object. A single-property
            // object used to fall through to the text path, where PSObject.ToString() cannot
            // stringify nested objects and silently produced `@{outer=}` — the nested value
            // was invisible even though it was reachable via `$o.outer.inner`. PowerShell
            // itself renders a one-column table here, so matching that loses nothing.
            if (properties.Count < 1)
            {
                return null;
            }

            displayName = psObject.ToString();
            if (string.IsNullOrWhiteSpace(displayName) || displayName == typeName)
            {
                displayName = typeName.Split('.').Last();
            }
        }

        var props = new Dictionary<string, object?>();
        foreach (var prop in psObject.Properties.Where(p => p.IsGettable && !p.Name.StartsWith("PS")))
        {
            try
            {
                var value = prop.Value;
                props[prop.Name] = ObjectTypeConverterHelpers.ConvertPropertyValue(value);
            }
            catch
            {
                props[prop.Name] = "<error reading value>";
            }
        }

        // PSObject.ToString() renders a nested PSObject as nothing, leaving an empty value
        // slot (`@{outer=}`) that hides the value from the row label entirely. props has
        // already been converted and does handle nesting, so rebuild the summary from it.
        // For a genuinely null property this produces the same `@{a=}` PowerShell shows.
        if (kind == ObjectKind.Generic && displayName is not null && HasEmptyValueSlot(displayName))
        {
            displayName = "@{" + string.Join("; ", props.Select(p => $"{p.Key}={FormatSummaryValue(p.Value)}")) + "}";
        }

        var (columns, columnValues) = GetTableColumns(baseObject, kind);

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
            Actions = actions
        };
    }

    /// <summary>
    /// True when a PSObject.ToString() summary contains a key with no value — `@{a=}` or
    /// `@{a=; b=2}`. That is the signature of a value PSObject.ToString() could not render.
    /// </summary>
    private static bool HasEmptyValueSlot(string summary) =>
        System.Text.RegularExpressions.Regex.IsMatch(summary, @"=(?=[;}])");

    private static string FormatSummaryValue(object? value) => value switch
    {
        null => "",
        System.Collections.IEnumerable e when value is not string =>
            string.Join(", ", e.Cast<object?>().Select(v => v?.ToString() ?? "")),
        _ => value.ToString() ?? ""
    };

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(object obj, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.FileInfo when obj is System.IO.FileInfo fi => (
                [
                    new ColumnDef { Name = "Mode", Label = "Mode", Width = 6 },
                    new ColumnDef { Name = "LastWriteTime", Label = "LastWriteTime", Width = 22 },
                    new ColumnDef { Name = "Length", Label = "Length", Align = ColumnAlign.Right, Width = 12 },
                    new ColumnDef { Name = "Name", Label = "Name" }
                ],
                [
                    GetFileMode(fi),
                    fi.LastWriteTime.ToString("M/d/yyyy h:mm tt"),
                    fi.Length.ToString("N0"),
                    fi.Name
                ]
            ),
            ObjectKind.DirectoryInfo when obj is System.IO.DirectoryInfo di => (
                [
                    new ColumnDef { Name = "Mode", Label = "Mode", Width = 6 },
                    new ColumnDef { Name = "LastWriteTime", Label = "LastWriteTime", Width = 22 },
                    new ColumnDef { Name = "Length", Label = "Length", Align = ColumnAlign.Right, Width = 12 },
                    new ColumnDef { Name = "Name", Label = "Name" }
                ],
                [
                    GetDirectoryMode(di),
                    di.LastWriteTime.ToString("M/d/yyyy h:mm tt"),
                    "",
                    di.Name
                ]
            ),
            ObjectKind.Process when obj is System.Diagnostics.Process p => (
                [
                    new ColumnDef { Name = "Id", Label = "Id", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "CPU", Label = "CPU(s)", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "ProcessName", Label = "ProcessName" }
                ],
                [
                    p.Id.ToString(),
                    TryGetCpu(p),
                    p.ProcessName
                ]
            ),
            _ => ([], [])
        };
    }

    private static string GetFileMode(System.IO.FileInfo fi)
    {
        var mode = new char[6];
        mode[0] = fi.Attributes.HasFlag(FileAttributes.Directory) ? 'd' : '-';
        mode[1] = fi.Attributes.HasFlag(FileAttributes.Archive) ? 'a' : '-';
        mode[2] = fi.Attributes.HasFlag(FileAttributes.ReadOnly) ? 'r' : '-';
        mode[3] = fi.Attributes.HasFlag(FileAttributes.Hidden) ? 'h' : '-';
        mode[4] = fi.Attributes.HasFlag(FileAttributes.System) ? 's' : '-';
        mode[5] = fi.Attributes.HasFlag(FileAttributes.ReparsePoint) ? 'l' : '-';
        return new string(mode);
    }

    private static string GetDirectoryMode(System.IO.DirectoryInfo di)
    {
        var mode = new char[6];
        mode[0] = 'd';
        mode[1] = di.Attributes.HasFlag(FileAttributes.Archive) ? 'a' : '-';
        mode[2] = di.Attributes.HasFlag(FileAttributes.ReadOnly) ? 'r' : '-';
        mode[3] = di.Attributes.HasFlag(FileAttributes.Hidden) ? 'h' : '-';
        mode[4] = di.Attributes.HasFlag(FileAttributes.System) ? 's' : '-';
        mode[5] = di.Attributes.HasFlag(FileAttributes.ReparsePoint) ? 'l' : '-';
        return new string(mode);
    }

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
