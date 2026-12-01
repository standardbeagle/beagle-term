using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Capabilities;

/// <summary>A reading, or the reason there is none — never an empty reading standing in for a failure.</summary>
internal sealed record ProcessSampleOutcome(ProcessSampleResponse? Result, string? Error);

/// <summary>
/// GUI-side thin forwarder for the process-info capability: asks the host behind a session's
/// bridge for one reading of a set of pids. No sampling logic lives here, and the bridge is what
/// makes local / WSL / SSH the same call.
/// </summary>
internal sealed class ProcessInfoProxy
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly ISessionBridge _bridge;

    public ProcessInfoProxy(ISessionBridge bridge) => _bridge = bridge;

    public async Task<ProcessSampleOutcome> SampleAsync(IReadOnlyList<int> pids, CancellationToken cancellationToken = default)
    {
        var response = await _bridge
            .SendRequestAsync(ProcessInfoCapabilityMethods.Sample, new ProcessSampleRequest(pids), cancellationToken)
            .ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
        {
            return new(null, string.IsNullOrEmpty(response.Error?.Message)
                ? "The session's host could not sample its processes"
                : response.Error!.Message);
        }

        try
        {
            return new(result.Deserialize<ProcessSampleResponse>(Options) ?? throw new JsonException(), null);
        }
        catch (JsonException)
        {
            return new(null, "The session's host returned a malformed process sample");
        }
    }

    /// <summary>
    /// The directory a claude conversation was started in, as the host proves it from the
    /// conversation's own file; null when it cannot (an older daemon, an unknown id, no record).
    /// The caller then asks the user — a null is never a reason to pick a directory.
    /// </summary>
    public async Task<string?> ClaudeSessionCwdAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var response = await _bridge
            .SendRequestAsync(ProcessInfoCapabilityMethods.ClaudeSessionCwd, new ClaudeSessionCwdRequest(sessionId), cancellationToken)
            .ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result) return null;
        try
        {
            var answer = result.Deserialize<ClaudeSessionCwdResponse>(Options);
            return string.IsNullOrEmpty(answer?.Cwd) ? null : answer.Cwd;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
