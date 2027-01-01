namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// Who owns a surface: a live terminal, or a live <c>/acp</c> chat (<see cref="AgentChatCallers"/>), which has no process and no
/// pane. What the two do differently about a surface is decided here and nowhere else.
/// </summary>
internal sealed class SurfaceOwner
{
    private readonly Func<string> _name;
    private readonly Func<string, string, Task, Action<bool>?> _beginUserWait;

    private SurfaceOwner(string id, Func<string> name, Func<string, string, Task, Action<bool>?> beginUserWait)
    {
        Id = id;
        _name = name;
        _beginUserWait = beginUserWait;
    }

    public string Id { get; }

    /// <summary>What the window calls it. Worked out when it is asked for, as <see cref="MessageRpcHandler.Peer.Name"/> is.</summary>
    public string Name => _name();

    public string? PaneId { get; private init; }

    /// <summary>Where it is now: a terminal's pane's folder (kept current), else where it was started.</summary>
    public string? Cwd { get; private init; }

    public string? LaunchCwd { get; private init; }

    /// <summary>An <c>/acp</c> chat: it has no terminal to type a command into.</summary>
    public bool IsChat { get; private init; }

    /// <summary>
    /// It waits on the user for the surface <paramref name="thread"/>, and says so until the returned act is called with whether
    /// they answered. Null when it has ended. A chat's wait also ends with <paramref name="callerGone"/>.
    /// </summary>
    public Action<bool>? BeginUserWait(string thread, string question, Task callerGone) => _beginUserWait(thread, question, callerGone);

    public static SurfaceOwner Of(MessageRpcHandler.Peer terminal)
    {
        var process = terminal.Process;
        return new(terminal.Id, () => terminal.Name, (thread, question, _) =>
        {
            var wait = process.BeginUserWait(thread, $"Waiting for your answer: {question}");
            return answered => process.EndUserWait(wait, answered, DateTime.UtcNow);
        })
        {
            PaneId = terminal.PaneId, Cwd = terminal.Pane?.Cwd ?? process.LaunchCwd, LaunchCwd = process.LaunchCwd,
        };
    }

    /// <param name="beginUserWait">(caller id, thread, question, caller gone) → what ends the wait (<see cref="AcpRpcHandler.BeginUserWait"/>).</param>
    public static SurfaceOwner Of(AgentChatCallers.Chat chat, Func<string, string, string, Task, Action?>? beginUserWait) =>
        new(chat.Id, () => chat.Name, (thread, question, callerGone) =>
            beginUserWait?.Invoke(chat.Id, thread, question, callerGone) is { } end ? _ => end() : null)
        {
            Cwd = chat.Cwd, LaunchCwd = chat.Cwd, IsChat = true,
        };
}
