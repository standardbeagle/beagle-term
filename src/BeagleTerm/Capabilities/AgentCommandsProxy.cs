using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>A command listing, or why there is none (<see cref="Code"/>: <c>too-old</c>, the daemon's refusal code, or null).</summary>
internal sealed record AgentCommandsOutcome(AgentCommandListResponse? Result, string? Error, string? Code = null);

/// <summary>
/// GUI-side thin forwarder for <c>agentcmd.list</c>: asks the host behind a terminal's bridge which slash commands
/// the agent in it offers. No reading or parsing lives here; the bridge makes local / WSL / SSH the same call.
/// </summary>
internal sealed class AgentCommandsProxy
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly ISessionBridge _bridge;

    public AgentCommandsProxy(ISessionBridge bridge) => _bridge = bridge;

    public async Task<AgentCommandsOutcome> ListAsync(string processId, CancellationToken cancellationToken = default)
    {
        var response = await _bridge
            .SendRequestAsync(AgentCommandCapabilityMethods.List, new AgentCommandListRequest(processId), cancellationToken)
            .ConfigureAwait(false);
        if (response.IsError || response.Result is not { } result)
        {
            if (response.Error?.Code == JsonRpcProtocol.MethodNotFound)
                return new(null, "BeagleTerm on that computer is too old to list commands", "too-old");
            return new(null, string.IsNullOrEmpty(response.Error?.Message) ? "The host could not list the commands" : response.Error!.Message,
                response.Error is null ? null : "refused");
        }
        try
        {
            return new(result.Deserialize<AgentCommandListResponse>(Options) ?? throw new JsonException(), null);
        }
        catch (JsonException)
        {
            return new(null, "The host returned a malformed command list");
        }
    }
}
