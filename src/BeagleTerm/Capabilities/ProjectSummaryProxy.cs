using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>A host's project summary, or the reason there is none — never an empty list standing in for a failure.</summary>
internal sealed record ProjectSummaryOutcome(ProjectSummaryResponse? Result, string? Error, bool Unsupported = false);

/// <summary>
/// GUI-side thin forwarder for the project-summary capability: asks the daemon behind a bridge what its host's
/// projects are doing (<c>project.summary</c>). The aggregation is the daemon's; this only carries the answer.
/// </summary>
internal sealed class ProjectSummaryProxy
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly ISessionBridge _bridge;

    public ProjectSummaryProxy(ISessionBridge bridge) => _bridge = bridge;

    public async Task<ProjectSummaryOutcome> SummaryAsync(ProjectSummaryRequest request, CancellationToken cancellationToken = default)
    {
        var response = await _bridge
            .SendRequestAsync(ProjectSummaryCapabilityMethods.Summary, request, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
        {
            // An older daemon has no project.summary: "not reported here", said as such.
            return response.Error?.Code == JsonRpcProtocol.MethodNotFound
                ? new(null, "This host's session server is too old to summarize its projects", Unsupported: true)
                : new(null, "The host could not summarize its projects");
        }
        try
        {
            return new(result.Deserialize<ProjectSummaryResponse>(Options) ?? throw new JsonException(), null);
        }
        catch (JsonException)
        {
            return new(null, "The host returned a malformed project summary");
        }
    }
}
