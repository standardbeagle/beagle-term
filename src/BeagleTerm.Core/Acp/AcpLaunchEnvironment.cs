namespace BeagleTerm.Acp;

/// <summary>What <see cref="AcpService"/> asks its host for before it launches an agent.</summary>
/// <param name="SessionId">The chat's id (the client's name for it).</param>
/// <param name="Cwd">The directory the agent runs in.</param>
/// <param name="Command">The program as resolved (<see cref="AcpAgentLaunch.Command"/>).</param>
/// <param name="Agent">The registry entry, or null for an agent the registry does not know.</param>
public sealed record AcpLaunchRequest(string SessionId, string Cwd, string Command, AcpAgentDefinition? Agent);

/// <summary>
/// One MCP server handed to the agent in <c>session/new</c> / <c>session/load</c> (ACP's
/// <c>McpServerStdio</c>: <c>{name, command, args, env:[{name, value}]}</c>).
/// </summary>
public sealed record AcpMcpServer(string Name, string Command, IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env)
{
    /// <summary>The wire shape. <c>env</c> is an array of name/value pairs, as ACP spells it.</summary>
    public object ToWire() => new
    {
        name = Name,
        command = Command,
        args = Args.ToArray(),
        env = Env.Select(kv => new { name = kv.Key, value = kv.Value }).ToArray(),
    };
}

/// <summary>
/// The environment, identity and tools a host gives an agent it launches (design D7). The session
/// server fills it — the terminal's environment without <c>auto</c> secrets, a process token, and
/// <c>beaglectl mcp</c> — and <see cref="AcpService"/> applies it in one order:
/// <see cref="Process"/> → the registry's <see cref="AcpAgentDefinition.Environment"/> → <see cref="Identity"/>.
/// A host that supplies nothing (the GUI's no-bridge fallback, which has no daemon to prove an
/// identity to) launches the agent on its own inherited environment, as before.
/// </summary>
public sealed class AcpLaunchEnvironment
{
    private int _released;

    /// <summary>
    /// The agent's whole environment, REPLACING what the host process inherited; null keeps the
    /// inherited one. Built by the host (the terminal environment), never by Core.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Process { get; init; }

    /// <summary>
    /// The variables that say who the agent is (<c>BEAGLE_PROCESS_ID</c>, <c>BEAGLE_PROCESS_TOKEN</c>).
    /// Applied last, so neither the inherited environment nor a registry entry can shadow them.
    /// </summary>
    public IReadOnlyDictionary<string, string> Identity { get; init; } = new Dictionary<string, string>();

    /// <summary>The MCP servers passed in <c>session/new</c> / <c>session/load</c>.</summary>
    public IReadOnlyList<AcpMcpServer> McpServers { get; init; } = [];

    /// <summary>
    /// Applied to every line the agent writes (stdout and stderr) before anything reads it, so a token
    /// the agent prints never reaches a chat, a transcript or a log. Null: lines pass as written.
    /// </summary>
    public Func<string, string>? Redact { get; init; }

    /// <summary>Runs once, when the agent has exited or been dropped: the host revokes its identity.</summary>
    public Action? Release { get; init; }

    /// <summary>Runs <see cref="Release"/> once, whichever way the agent's end is learned first.</summary>
    internal void ReleaseOnce()
    {
        if (Interlocked.Exchange(ref _released, 1) == 1) return;
        Release?.Invoke();
    }

    /// <summary>
    /// The variables laid over <see cref="Process"/>: the registry's for this agent, then <see cref="Identity"/>.
    /// </summary>
    internal static Dictionary<string, string> Overlay(IReadOnlyDictionary<string, string>? registry,
        IReadOnlyDictionary<string, string>? identity)
    {
        var overlay = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in registry ?? new Dictionary<string, string>()) overlay[name] = value;
        foreach (var (name, value) in identity ?? new Dictionary<string, string>()) overlay[name] = value;
        return overlay;
    }
}
