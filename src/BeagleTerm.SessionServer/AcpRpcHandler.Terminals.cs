using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a window that only WATCHES a chat needs of its agent's terminals (the phone; a window that holds the chat
/// attaches the process itself): <c>acp.terminalRead {sessionId, terminalId}</c> → the end of the terminal's screen as
/// plain text, and whether it still runs. Addressed by chat AND terminal, so it reads that chat's terminals and no
/// other process of the host; it claims nothing and moves nobody's screen. Bounded: the caller polls it.
/// </summary>
internal sealed partial class AcpRpcHandler
{
    private void RegisterTerminals()
    {
        Register("acp.terminalKill", RpcWork.Plumbing, HandleTerminalKill);
        Register("acp.terminalRead", RpcWork.Plumbing, HandleTerminalRead);
    }

    private async Task HandleTerminalRead(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var sessionId = request.GetStringParam("sessionId");
        var terminalId = request.GetStringParam("terminalId");
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(terminalId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'terminalId' parameter", ct);
            return;
        }
        if (_terminals?.Read(sessionId, terminalId) is { } read) await client.WriteResponseAsync(request.Id, read, ct);
        else
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, TerminalGone, new { reason = "terminal-gone" }, ct);
    }

    private const string TerminalGone = "That terminal is no longer open: the agent released it, or its chat has ended";
}
