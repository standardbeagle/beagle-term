using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.AgentCommands;

/// <summary>
/// Handles <c>agentcmd.list {processId}</c> → <see cref="AgentCommandListResponse"/>: the slash commands the agent in
/// one of this daemon's terminals offers, read from this host's files (<see cref="AgentCommandCatalog"/>). The caller
/// names only the terminal: which agent runs there and in which directory are the daemon's own records
/// (<see cref="Resolve"/>, wired by the session server), so no path crosses the wire either way.
/// </summary>
internal sealed class AgentCommandsRpcHandler : CapabilityHandler
{
    public override string CapabilityId => CapabilityIds.AgentCommands;

    /// <summary>A terminal's detected agent and working directory; null when this daemon has no such terminal.</summary>
    public required Func<string, (string? Agent, string? Cwd)?> Resolve { get; init; }

    /// <summary>Where the agents keep their files; a test seam.</summary>
    public Func<AgentHomes> Homes { get; init; } = AgentHomes.FromEnvironment;

    public AgentCommandsRpcHandler()
    {
        Register(AgentCommandCapabilityMethods.List, RpcWork.Plumbing, HandleList);
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        if (request.GetStringParam("processId") is not { Length: > 0 } processId)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "processId is required", cancellationToken);
            return;
        }
        if (Resolve(processId) is not { } terminal)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "No such terminal", cancellationToken);
            return;
        }
        try
        {
            // A file walk: off the dispatch thread.
            var listing = await Task.Run(() => AgentCommandCatalog.List(terminal.Agent, terminal.Cwd, Homes()), cancellationToken);
            await client.WriteResponseAsync(request.Id, listing, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, AgentCommandCapabilityMethods.List, ex, cancellationToken);
        }
    }
}
