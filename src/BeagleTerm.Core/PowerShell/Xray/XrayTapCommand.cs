using System.Management.Automation;

namespace BeagleTerm.PowerShell.Xray;

/// <summary>
/// <c>Invoke-BeagleXrayTap &lt;stage&gt;</c> — the pass-through <see cref="PipelineXrayPlan"/> puts between two
/// stages. It records each object for the X-ray and writes it on exactly as it arrived: a collection that came
/// down the pipeline as ONE object (<c>Write-Output -NoEnumerate</c>) is not unrolled, and a <c>$null</c> stays a
/// <c>$null</c>. With no recorder in the session (someone typed it) it is a plain pass-through.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BeagleXrayTap")]
public sealed class XrayTapCommand : PSCmdlet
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
        WriteObject(InputObject, enumerateCollection: false);
    }
}
