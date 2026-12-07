using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Xray;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon's side of the pipeline X-ray: whether it is on, and the <c>sm.xray</c> notification
/// (<c>{ sessionId, executionId, stages, limits }</c>) a captured command's report goes out as. The capture itself
/// is the engine's (<see cref="PipelineXrayPlan"/>, <see cref="XrayRecorder"/>); a client asks for it per command
/// with <c>sm.exec { xray: true }</c>.
/// </summary>
internal static class XrayCapture
{
    /// <summary>Set to <c>off</c> to never capture, whatever a client asks.</summary>
    public const string EnvVar = "BEAGLE_XRAY";

    /// <summary>The most sample bytes one report carries across every stage; later stages keep their counts only.</summary>
    internal const long MaxReportSampleBytes = 2L * 1024 * 1024;

    public static bool Enabled =>
        !string.Equals(Environment.GetEnvironmentVariable(EnvVar), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>The report as sent: stage text and sample rows redacted like every other output, and bounded.</summary>
    internal static XrayReport Bound(XrayReport report)
    {
        long total = 0;
        var stages = new List<XrayStage>(report.Stages.Count);
        foreach (var stage in report.Stages)
        {
            var samples = stage.Samples.Select(r => Secrets.SecretText.Redact(r)).ToList();
            var size = ResultObjectWindow.EstimateSize(samples);
            var truncated = stage.SamplesTruncated;
            if (total + size > MaxReportSampleBytes)
            {
                samples = [];
                truncated = stage.Samples.Count > 0 || truncated;
                size = 0;
            }
            total += size;
            stages.Add(stage with
            {
                Text = Secrets.SecretText.Redact(stage.Text),
                Samples = samples,
                SamplesTruncated = truncated,
                DroppedSampleIds = samples.Count == 0 ? [] : stage.DroppedSampleIds,
            });
        }
        return report with { Stages = stages };
    }

    public static string Notification(string sessionId, string executionId, XrayReport report)
    {
        var bounded = Bound(report);
        return JsonRpcProtocol.SerializeNotification("sm.xray", new
        {
            sessionId,
            executionId,
            stages = bounded.Stages,
            limits = bounded.Limits,
        });
    }
}
