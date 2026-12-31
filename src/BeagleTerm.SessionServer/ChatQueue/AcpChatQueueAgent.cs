using BeagleTerm.Acp;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The prompt queue's view of an ACP agent. ACP drains through <see cref="AcpService.StartTurn"/>, whose
/// "still answering" refusal stays as the internal check that no two prompts are ever in flight.
/// </summary>
internal sealed class AcpChatQueueAgent(AcpService acp, Func<string, Task>? saved = null) : IChatQueueAgent
{
    public bool IsTurnRunning(string chatId) => acp.IsTurnInFlight(chatId);

    public bool HasPendingQuestion(string chatId) => acp.PendingPermissionRequestIds(chatId).Count > 0;

    // The turn itself is reported by the agent's events (idle, error); its task never faults.
    public void StartTurn(string chatId, string text, Action accepted) => _ = acp.StartTurn(chatId, text, accepted);

    public Task SavedAsync(string chatId) => saved?.Invoke(chatId) ?? Task.CompletedTask;

    public void Interrupt(string chatId) => acp.Abort(chatId);
}
