using System.Management.Automation;

namespace BeagleTerm.PowerShell.Xray;

/// <summary>
/// <c>Invoke-BeagleXrayTap &lt;stage&gt;</c> — the pass-through <see cref="PipelineXrayPlan"/> puts between two
/// stages. It records each object for the X-ray and writes it on exactly as it arrived: a collection that came
/// down the pipeline as ONE object (<c>Write-Output -NoEnumerate</c>) is not unrolled, and a <c>$null</c> stays a
/// <c>$null</c>. With no recorder in the session (someone typed it) it is a plain pass-through.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BeagleXrayTap")]
public sealed class XrayTapCommand : PSCmdlet, IDisposable
{
    /// <summary>The session variable the engine sets to the running command's recorder.</summary>
    public const string RecorderVariable = "__BeagleXray";

    [Parameter(Position = 0)]
    public int Stage { get; set; }

    [Parameter(ValueFromPipeline = true)]
    [AllowNull]
    public PSObject? InputObject { get; set; }

    private XrayRecorder? _recorder;

    protected override void BeginProcessing()
    {
        var value = SessionState.PSVariable.GetValue(RecorderVariable);
        _recorder = (value is PSObject wrapped ? wrapped.BaseObject : value) as XrayRecorder;
    }

    protected override void ProcessRecord()
    {
        _recorder?.Record(Stage, InputObject);
        try
        {
            WriteObject(InputObject, enumerateCollection: false);
        }
        catch
        {
            // The next stage runs inside this call: whatever breaks out of it (-First, an error, break) began there.
            // A cancel looks the same from here (PowerShell makes a PipelineStoppedException of them all): see below.
            _recorder?.BrokenByNext(Stage);
            throw;
        }
    }

    /// <summary>
    /// Runs only once the stage before has emitted everything; a stage a later one stopped early
    /// (<c>Select-Object -First</c>) never gets its end, and neither does this. That difference is how the X-ray
    /// tells "cut off by the stop" from "dropped".
    /// </summary>
    protected override void EndProcessing() => _recorder?.Completed(Stage);

    /// <summary>
    /// PowerShell disposes a pipeline's commands as soon as it is over: if the run is being cancelled then, the cancel
    /// came while this pipeline ran. <c>StopProcessing</c> cannot tell: past a <c>-First</c> it is never called, and
    /// otherwise it can come after the pipeline has broken off. A cancel in a later statement comes after this.
    /// </summary>
    public void Dispose()
    {
        if (Stopping) _recorder?.Cancelled();
    }
}
