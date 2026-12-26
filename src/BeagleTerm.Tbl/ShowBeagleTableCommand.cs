using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Text.RegularExpressions;

namespace BeagleTerm.Tbl;

/// <summary>
/// <c>Get-Process | tbl</c>: the output as a table in the BeagleTerm window, beside the terminal it was typed in. The
/// objects stay in this session: only their column text, sort values and row numbers leave it. With <c>-PassThru</c> it
/// waits for the rows the person ticks there and puts the original objects on the pipeline, as <c>Out-GridView</c> does.
/// </summary>
[Cmdlet(VerbsCommon.Show, "BeagleTable")]
[Alias("tbl")]
[OutputType(typeof(PSObject))]
public sealed class ShowBeagleTableCommand : PSCmdlet
{
    private readonly List<PSObject> _kept = new List<PSObject>();
    private readonly object _gate = new object();
    private long _seen;
    private BctlRun? _run;
    private bool _stopped;
    private bool _formatted;

    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    /// <summary>What the table is called. Default: the command it came from.</summary>
    [Parameter(Position = 0)]
    [ValidateLength(1, 80)]
    public string? Title { get; set; }

    /// <summary>A second name keeps a second table beside the first; the same name replaces it.</summary>
    [Parameter]
    [ValidatePattern(@"^[A-Za-z0-9._-]{1,40}$")]
    public string Name { get; set; } = "tbl";

    /// <summary>Wait for the rows ticked in the table and return their objects.</summary>
    [Parameter]
    public SwitchParameter PassThru { get; set; }

    protected override void ProcessRecord()
    {
        if (InputObject is null) return;
        // PowerShell shows a dictionary as its entries, so a table of one has a row for each.
        if (InputObject.BaseObject is IDictionary entries)
        {
            foreach (DictionaryEntry e in entries) Keep(PSObject.AsPSObject(e));
            return;
        }
        if (InputObject.TypeNames.Count > 0 && InputObject.TypeNames[0].StartsWith("Microsoft.PowerShell.Commands.Internal.Format.", StringComparison.Ordinal))
        {
            _formatted = true;
            return;
        }
        Keep(InputObject);
    }

    private void Keep(PSObject o)
    {
        _seen++;
        if (_kept.Count < TableDocument.MaxRows) _kept.Add(o);
    }

    protected override void EndProcessing()
    {
        if (_formatted)
        {
            Fail("FormattedInput", ErrorCategory.InvalidArgument, "Format-Table and Format-List turn objects into text. Replace the formatting command with tbl.");
            return;
        }
        if (_kept.Count == 0)
        {
            WriteWarning("No output to show in a table.");
            return;
        }
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEAGLE_PROCESS_ID")))
        {
            Fail("NotInBeagleTerm", ErrorCategory.InvalidOperation, "tbl shows its table in the BeagleTerm window, so it works only in a BeagleTerm terminal.");
            return;
        }
        var bctl = Tools.Bctl;
        if (bctl is null)
        {
            Fail("NoBctl", ErrorCategory.ObjectNotFound, "tbl cannot find BeagleTerm's command-line tool. Open a new terminal and try again.");
            return;
        }

        var columns = TableColumns.For(_kept[0], FormatViews);
        var document = TableDocument.Build(Title ?? DefaultTitle(MyInvocation.Line, MyInvocation.OffsetInLine, MyInvocation.ScriptLineNumber), columns, _kept, _seen);
        try
        {
            using var run = Start(bctl, document);
            if (run is null) return;
            if (PassThru) Wait(run);
            else Shown(run);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is IOException || ex is InvalidOperationException)
        {
            if (!_stopped) Fail("BctlFailed", ErrorCategory.ConnectionError, "Could not show the table: " + ex.Message);
        }
        finally
        {
            lock (_gate) _run = null;
        }
    }

    private BctlRun? Start(string bctl, string document)
    {
        lock (_gate)
        {
            if (_stopped) return null;
            return _run = BctlRun.Start(bctl, PassThru ? "widget pick " + Name : "widget publish " + Name + " --json - --prompt", document, keepOpen: PassThru);
        }
    }

    /// <summary>Ctrl+C, or a later command that needs no more: comes on another thread, and must end the wait at once.</summary>
    protected override void StopProcessing()
    {
        lock (_gate)
        {
            _stopped = true;
            _run?.Cancel();
        }
    }

    private void Shown(BctlRun run)
    {
        while (run.Next() is { } step)
        {
            if (step.State == "refused") { Refused(step.Message); return; }
            if (step.State != "published") continue;
            if (step.Window == false) WriteWarning("No BeagleTerm window is open. The table will appear when you open one.");
            return;
        }
        if (!_stopped) Refused(run.ErrorText);
    }

    private void Wait(BctlRun run)
    {
        var waiting = false;
        while (run.Next() is { } step)
        {
            switch (step.State)
            {
                case "waiting":
                    if (!waiting)
                    {
                        waiting = true;
                        Say("Tick rows in the table and press \"Use ticked rows\". Ctrl+C stops waiting.");
                        if (step.Window == false) WriteWarning("No BeagleTerm window is open. Open one to tick rows.");
                    }
                    else if (step.Window == false) WriteWarning("The BeagleTerm window closed. tbl is still waiting. Reopen the window to tick rows.");
                    else if (step.Window == true) Say("The BeagleTerm window is open again.");
                    break;
                case "returned":
                    Return(step.Rows ?? new string[0]);
                    return;
                case "closed":
                    Say("The table was closed. Nothing was returned.");
                    return;
                case "cancelled":
                    return;
                case "gone":
                    Fail("WaitLost", ErrorCategory.ConnectionError, step.Reason == "restarted"
                        ? "BeagleTerm's session server restarted, so the table is gone. Nothing was returned."
                        : "The connection to BeagleTerm's session server was lost. Nothing was returned.");
                    return;
                case "refused":
                    Refused(step.Message);
                    return;
            }
        }
        if (!_stopped) Refused(run.ErrorText);
    }

    private void Return(string[] rows)
    {
        var picked = rows.Select(r => int.TryParse(r, out var i) && i >= 0 && i < _kept.Count ? _kept[i] : null).Where(o => o is not null).ToList();
        Say(picked.Count == 1 ? "1 object returned to your prompt." : picked.Count + " objects returned to your prompt.");
        foreach (var o in picked) WriteObject(o);
    }

    private void Refused(string? why) =>
        Fail("Refused", ErrorCategory.InvalidOperation, "Could not show the table" + (string.IsNullOrWhiteSpace(why) ? "." : ": " + why!.Trim()));

    private void Fail(string id, ErrorCategory category, string message) =>
        WriteError(new ErrorRecord(new InvalidOperationException(message), id, category, null));

    /// <summary>As Write-Host: on the screen, never in the pipeline.</summary>
    private void Say(string text) => WriteInformation(new HostInformationMessage { Message = text }, new[] { "PSHOST" });

    /// <summary>The views PowerShell itself would choose from for a type.</summary>
    private IEnumerable<PSObject> FormatViews(string typeName)
    {
        try
        {
            return InvokeCommand.InvokeScript(
                "param($t, $v) Microsoft.PowerShell.Utility\\Get-FormatData -TypeName $t -PowerShellVersion $v -ErrorAction Ignore",
                true, System.Management.Automation.Runspaces.PipelineResultTypes.None, null, typeName, Host.Version.Major >= 5 ? Host.Version : new Version(5, 1));
        }
        catch (RuntimeException ex) when (ex is not PipelineStoppedException)
        {
            WriteVerbose("No format data for " + typeName + ": " + ex.Message);
            return new PSObject[0];
        }
    }

    private static readonly Regex CommandWord = new Regex(@"^[A-Za-z][\w.-]*$");

    /// <summary>
    /// The name of the command the rows came from, or "Table". Only the name PowerShell's own parser finds is taken: the
    /// arguments stay in the session, since one of them may be a password. A later line of a longer input gives no name,
    /// because it can begin inside an argument and PowerShell passes on that line alone.
    /// </summary>
    internal static string DefaultTitle(string? line, int offset, int lineNumber)
    {
        var name = lineNumber == 1 && !string.IsNullOrEmpty(line) ? FirstCommand(line!, offset - 1) : null;
        return (name is { Length: <= 60 } && CommandWord.IsMatch(name) ? name : "Table") + " \u00b7 from your prompt";
    }

    /// <summary>The first command of the pipeline that has a later one at <paramref name="at"/>, or null.</summary>
    private static string? FirstCommand(string line, int at)
    {
        var pipeline = Parser.ParseInput(line, out _, out _)
            .FindAll(a => a is PipelineAst && a.Extent.StartOffset <= at && at < a.Extent.EndOffset, true)
            .OrderBy(a => a.Extent.EndOffset - a.Extent.StartOffset).FirstOrDefault() as PipelineAst;
        return pipeline?.PipelineElements[0] is CommandAst first && first.Extent.EndOffset <= at ? first.GetCommandName() : null;
    }
}

/// <summary>Where the module's one tool is. Read when the module loads: its folder may be tidied away while a shell still runs.</summary>
public sealed class Tools : IModuleAssemblyInitializer
{
    internal static string? Bctl { get; private set; }

    public void OnImport()
    {
        var here = Path.GetDirectoryName(typeof(Tools).Assembly.Location) ?? ".";
        var file = Path.DirectorySeparatorChar == '\\' ? "bctl.exe" : "bctl";
        // The daemon loads a copy, so that a shell never holds the install's files open; the copy names its install.
        var named = Path.Combine(here, "tools.path");
        var tools = File.Exists(named) ? File.ReadAllText(named).Trim() : Path.Combine(here, "..");
        var path = Path.GetFullPath(Path.Combine(tools, file));
        Bctl = File.Exists(path) ? path : null;
    }
}
