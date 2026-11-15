using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Renders the internal records <c>Format-Table</c> / <c>Format-List</c> / <c>Format-Wide</c>
/// emit, as they arrive, on a runspace of its own.
///
/// The records only mean something to an Out-* cmdlet, and the session's runspace is busy
/// running the very command that produces them — so they used to be buffered and rendered when
/// the command ended, and <c>Get-Process | Format-Table</c> over a slow source showed nothing
/// until it finished. Here each sequence (FormatStartData … FormatEndData) is fed to a
/// long-lived <c>Out-String -Stream</c> pipeline, which writes the header when the group starts
/// and one line per entry — exactly what a console would show, because it is the same cmdlet.
///
/// One thing it inherits is worth knowing before debugging "the first row is late". A table whose
/// columns carry no widths (any object without a table view) is sized by the OUT side, from the
/// entries of its first 300 ms, and Out-String consults the clock only when a record arrives. So
/// those entries come out with the first record that arrives after the window — a lone first row
/// waits for the second, in a pwsh console too — and every later row is immediate. Tables with a
/// view's own widths, and lists, have nothing to size and stream from the first entry. Cutting
/// the window short here would mean closing the pipeline and resuming it, and the resumed half
/// is sized from different rows: two halves of one table with different column widths.
///
/// The runspace is built on the first format record this engine ever sees, not before: it holds
/// one cmdlet and nothing else (measured ~10-20 ms to open), and most sessions never format.
///
/// Not thread-safe by itself; every member is called under the engine's per-command lock or
/// after the command's pipeline has stopped.
/// </summary>
internal sealed class FormatRecordRenderer : IDisposable
{
    private const string FormatNamespace = "Microsoft.PowerShell.Commands.Internal.Format";

    // A render that does not finish is a rendering-runspace fault, never the user's command;
    // bounded so it cannot hold the session's pipeline thread forever.
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Records one rendering pipeline takes before it is closed and resumed (header replayed).
    /// The input collection is append-only for the pipeline's life: even with its records
    /// released on enumeration (below) it keeps one slot per record, and without that release it
    /// keeps every record — so an endless <c>… | Format-Table</c> grew without bound. A resumed
    /// table re-sizes columns that carry no view widths; at this count that is a rare seam.
    /// </summary>
    public const int MaxRecordsPerPipeline = 100_000;

    // PSDataCollection keeps every item it was given, even after the pipeline read it, unless its
    // internal ReleaseOnEnumeration is set (which nulls the slot as the reader passes it). The
    // flag is not public, so it is set by reflection when present; if a PowerShell update removes
    // it the pipeline cap above still bounds what is held.
    private static readonly System.Reflection.PropertyInfo? ReleaseOnEnumeration =
        typeof(PSDataCollection<PSObject>).GetProperty(
            "ReleaseOnEnumeration",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

    private readonly object _gate = new();
    private int _recordsInPipeline;

    internal int RecordLimit { get; init; } = MaxRecordsPerPipeline;

    /// <summary>Test seam: records the open pipeline's input collection still references.</summary>
    internal int RetainedInputRecords
    {
        get
        {
            lock (_gate)
            {
                if (_input is not { } input)
                    return 0;
                var n = 0;
                for (var i = 0; i < input.Count; i++)
                    if (input[i] is not null)
                        n++;
                return n;
            }
        }
    }

    /// <summary>Test seam: slots in the open pipeline's input collection.</summary>
    internal int InputSlots
    {
        get { lock (_gate) return _input?.Count ?? 0; }
    }
    private Runspace? _runspace;
    private bool _disposed;

    private System.Management.Automation.PowerShell? _pipeline;
    private PSDataCollection<PSObject>? _input;
    private IAsyncResult? _invocation;

    // Kept so a sequence that had to be closed early (see Flush) can be resumed with its
    // header: a bare FormatEntryData is "not in the correct sequence" to a fresh Out-String.
    private PSObject? _sequenceStart;
    private PSObject? _groupStart;

    // Blank lines are held until text follows them, so a table's trailing blank line is
    // dropped while the ones inside it survive (what the buffered render's TrimEnd did).
    private int _pendingBlankLines;

    public static bool IsFormatRecord(PSObject psObject) =>
        psObject.BaseObject?.GetType().Namespace == FormatNamespace;

    /// <summary>
    /// Feeds one format record. Lines it produces reach <paramref name="onOutput"/> shortly
    /// after, from the rendering thread; a FormatEndData completes the sequence before returning.
    /// </summary>
    public void Add(PSObject record, Action<OutputBlock> onOutput)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            var name = record.BaseObject.GetType().Name;

            try
            {
                if (name == "FormatStartData")
                {
                    // A new sequence while one is open means the last was cut short.
                    Close();
                    _sequenceStart = record;
                    _groupStart = null;
                }
                else if (name == "GroupStartData")
                {
                    _groupStart = record;
                }
                else if (name == "FormatEntryData" && _recordsInPipeline >= RecordLimit)
                {
                    // Bound the input collection: close this pipeline and resume the sequence
                    // in a fresh one, which replays its header below.
                    Close();
                }

                if (_pipeline is null)
                {
                    Open(onOutput);

                    // Resuming a sequence that Flush closed early: replay its opening records.
                    if (name != "FormatStartData" && _sequenceStart is not null)
                    {
                        _input!.Add(_sequenceStart);
                        _recordsInPipeline++;
                        if (name != "GroupStartData" && _groupStart is not null)
                        {
                            _input.Add(_groupStart);
                            _recordsInPipeline++;
                        }
                    }
                }

                _input!.Add(record);
                _recordsInPipeline++;

                if (name == "GroupEndData")
                {
                    _groupStart = null;
                }
                else if (name == "FormatEndData")
                {
                    Close();
                    _sequenceStart = null;
                    _groupStart = null;
                }
            }
            catch (Exception ex)
            {
                // Never let a formatting failure take the command down with it.
                Console.Error.WriteLine($"Failed to render Format-* output: {ex.Message}");
                Abandon();
            }
        }
    }

    /// <summary>
    /// Renders everything fed so far and waits for it to be delivered. Called before anything
    /// else is emitted, so a table never lands after output that followed it, and when the
    /// command ends — completed, cancelled or failed — so what arrived is still shown.
    /// </summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            try
            {
                Close();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to render Format-* output: {ex.Message}");
                Abandon();
            }
        }
    }

    /// <summary>Ends the command: flushes, and forgets any sequence left open by it.</summary>
    public void EndCommand()
    {
        Flush();
        lock (_gate)
        {
            _sequenceStart = null;
            _groupStart = null;
        }
    }

    private void Open(Action<OutputBlock> onOutput)
    {
        _runspace ??= CreateRunspace();

        var pipeline = System.Management.Automation.PowerShell.Create();
        pipeline.Runspace = _runspace;
        // No -Width, as before: with no host UI behind the runspace Out-String falls back to
        // its default, the same one Format-* used in the session runspace to size the columns.
        pipeline.AddCommand("Out-String").AddParameter("Stream");

        var input = new PSDataCollection<PSObject>();
        try { ReleaseOnEnumeration?.SetValue(input, true); } catch { /* the cap still bounds it */ }
        var output = new PSDataCollection<PSObject>();
        _pendingBlankLines = 0;
        _recordsInPipeline = 0;

        output.DataAdded += (sender, e) =>
        {
            var collection = (PSDataCollection<PSObject>)sender!;
            var line = collection[e.Index]?.ToString() ?? "";
            collection.RemoveAt(e.Index);

            // Single writer (the rendering pipeline's thread), so no lock: taking _gate here
            // would deadlock against Close(), which holds it while waiting for this thread.
            if (string.IsNullOrWhiteSpace(line))
            {
                _pendingBlankLines++;
                return;
            }

            if (_pendingBlankLines > 0)
            {
                line = string.Concat(Enumerable.Repeat(Environment.NewLine, _pendingBlankLines)) + line;
                _pendingBlankLines = 0;
            }

            onOutput(new OutputBlock { Content = line, Stream = OutputStream.Stdout });
        };

        _invocation = pipeline.BeginInvoke(input, output);
        _pipeline = pipeline;
        _input = input;
    }

    /// <summary>
    /// Completes the open pipeline and waits until every line has been delivered. Out-String
    /// renders a sequence cut off before its GroupEnd/FormatEnd as the rows that did arrive.
    /// </summary>
    private void Close()
    {
        if (_pipeline is not { } pipeline)
            return;

        var input = _input!;
        var invocation = _invocation!;
        _pipeline = null;
        _input = null;
        _invocation = null;

        try
        {
            input.Complete();
            if (invocation.AsyncWaitHandle.WaitOne(DrainTimeout))
                pipeline.EndInvoke(invocation);
            else
                pipeline.Stop();
        }
        finally
        {
            pipeline.Dispose();
        }
    }

    private void Abandon()
    {
        var pipeline = _pipeline;
        _pipeline = null;
        _input = null;
        _invocation = null;
        _sequenceStart = null;
        _groupStart = null;

        try { pipeline?.Stop(); } catch { }
        try { pipeline?.Dispose(); } catch { }
    }

    /// <summary>
    /// A runspace holding Out-String and nothing else: no providers, no modules, no language.
    /// The records are fully formatted already, so nothing else is ever consulted.
    /// </summary>
    private static Runspace CreateRunspace()
    {
        var iss = InitialSessionState.Create();
        iss.Commands.Add(new SessionStateCmdletEntry(
            "Out-String", typeof(Microsoft.PowerShell.Commands.OutStringCommand), null));

        var runspace = RunspaceFactory.CreateRunspace(iss);
        runspace.Open();
        return runspace;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;

            Abandon();
            try { _runspace?.Dispose(); } catch { }
            _runspace = null;
        }
    }
}
