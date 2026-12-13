namespace BeagleTerm.Acp;

/// <summary>
/// One ACP agent BeagleTerm knows by name: what it is called, what runs it in ACP mode, and what to tell a user
/// whose host does not have it. The shape a picker lists (<see cref="Id"/>, <see cref="DisplayName"/>,
/// <see cref="Offered"/>) and the shape a launch reads (<see cref="Executable"/>, <see cref="Args"/>,
/// <see cref="Environment"/>) are the same record, so a future picker and per-agent launch settings sit on this
/// table rather than beside it.
/// </summary>
/// <param name="Id">What <c>/acp &lt;id&gt;</c> takes, and a picker's stable key (<c>copilot</c>, <c>cursor</c>).</param>
/// <param name="DisplayName">How the agent is named to the user.</param>
/// <param name="Executable">The program to run (<c>codex-acp</c>, Cursor's <c>agent</c>), found on the host's PATH.</param>
/// <param name="Args">The arguments that make it speak ACP on stdio.</param>
/// <param name="InstallHint">How to install it and sign in, from the vendor's own docs. Null for a legacy mapping.</param>
/// <param name="Offered">
/// Listed as a built-in <c>/acp</c> agent. A legacy mapping (an end-of-life CLI) is not offered but keeps its launch,
/// so a user's own <c>/acp gemini</c> or <c>BEAGLE_ACP_COMMAND</c> still works.
/// </param>
public sealed record AcpAgentDefinition(
    string Id, string DisplayName, string Executable, string[] Args, string? InstallHint, bool Offered)
{
    /// <summary>
    /// Variables set on the agent's process at launch (<see cref="AcpConnection.Launch"/>), over what the daemon
    /// inherited. Empty for every built-in today. This is the hook for per-agent launch environment — the terminal's
    /// environment, its process token, the beaglectl MCP server — which the daemon fills here rather than in a
    /// component or a second table.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// What a user runs in a terminal to sign this agent in (D9), shown on the chat's signed-out card. Only a
    /// command checked against the vendor's own docs is recorded; null means "not verified", and the card falls
    /// back to the agent's own <c>authMethods</c> descriptions (<see cref="AcpSignIn"/>). The P1 login terminal
    /// beside the chat runs this same value.
    /// </summary>
    public string? LoginCommand { get; init; }

    /// <summary>
    /// The agent's own configuration already registers BeagleTerm's MCP server, so the daemon does not pass
    /// <c>beaglectl mcp</c> in <c>mcpServers</c> (design D7). A flag, not a probe: every CLI keeps its MCP
    /// configuration somewhere else, in several scopes, and some do not document where. False for every
    /// built-in — they get the server from the chat, with the chat's identity.
    /// </summary>
    public bool SkipBeagleMcp { get; init; }
}

/// <summary>What a spec resolved to: the program, its arguments, and the agent it is (null for an unknown one).</summary>
public sealed record AcpAgentLaunch(string Command, string[] Args, AcpAgentDefinition? Agent);

/// <summary>
/// The ACP agents <c>/acp</c> knows by name — the daemon's one answer to "which agent is this, how is it run in ACP
/// mode, and how does a user get it". <c>/acp</c> is the only agent chat that speaks a protocol (the other is
/// <c>/claude</c>, the real Claude CLI over pipes), so choosing GitHub Copilot, Antigravity, opencode, Codex or Cursor
/// is choosing an entry here: <c>/acp copilot</c>, <c>/acp agy</c>, <c>/acp cursor</c>. The UI passes the name it
/// was given; it never knows the program or its flags.
/// <para>
/// An entry is found by its <see cref="AcpAgentDefinition.Id"/> or by its executable's file name, so <c>/acp
/// codex</c>, <c>/acp codex-acp</c> and <c>/acp /usr/local/bin/codex-acp</c> are one agent. A command with no entry
/// launches bare: the correct default for a dedicated ACP adapter, and it keeps an unknown agent usable without a
/// code change. Arguments a user types are honoured verbatim (<c>/acp my-agent --serve</c>).
/// </para>
/// </summary>
public static class AcpAgentRegistry
{
    /// <summary>Every agent known by name, offered ones first in the order they are presented.</summary>
    public static IReadOnlyList<AcpAgentDefinition> Agents { get; } =
    [
        // https://docs.github.com/en/copilot/reference/acp-server — "copilot --acp --stdio".
        // Install: https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli
        new("copilot", "GitHub Copilot CLI", "copilot", ["--acp", "--stdio"],
            "Install it with `npm install -g @github/copilot` (or `winget install GitHub.Copilot`, or " +
            "`brew install --cask copilot-cli`), then run `copilot` once and sign in with /login.",
            Offered: true)
        {
            // Verified: docs.github.com/en/copilot/how-tos/copilot-cli/set-up-copilot-cli/authenticate-copilot-cli
            // ("copilot login" starts the OAuth device flow; `/login` inside copilot is the same flow).
            LoginCommand = "copilot login",
        },

        // Google Antigravity's official ACP agent: `agy acp` (what T3 Code launches, pingdotgg/t3code#9348).
        // Install: https://antigravity.google/docs/getting-started
        new("agy", "Antigravity", "agy", ["acp"],
            "Install it with `curl -fsSL https://antigravity.google/cli/install.sh | bash` " +
            "(Windows PowerShell: `irm https://antigravity.google/cli/install.ps1 | iex`), then run `agy` once to sign in.",
            Offered: true)
        {
            // Verified: antigravity.google/docs/cli/install — there is no `agy login` subcommand; the first launch of
            // `agy` runs the Google sign-in (a browser, or a printed URL over SSH).
            LoginCommand = "agy",
        },

        // https://opencode.ai/docs/acp/ — "opencode acp". Matches AcpService.DefaultAgentCommand: this is what bare
        // `/acp` launches. Install: https://opencode.ai/docs/
        new("opencode", "opencode", "opencode", ["acp"],
            "Install it with `curl -fsSL https://opencode.ai/v2/install | bash` (or `npm install -g @opencode/cli`; " +
            "on Windows, the zip from opencode.ai), then sign in with `opencode auth login`.",
            Offered: true)
        {
            // Verified: opencode.ai/docs (providers) and the agent's own authMethods description
            // ("Run `opencode auth login` in the terminal").
            LoginCommand = "opencode auth login",
        },

        // OpenAI Codex through the official ACP adapter, which speaks ACP on stdio with no arguments and bundles a
        // compatible Codex. https://github.com/agentclientprotocol/codex-acp
        new("codex", "Codex", "codex-acp", [],
            "Install the ACP adapter with `npm install -g @agentclientprotocol/codex-acp`, then sign in with ChatGPT " +
            "when the chat asks, or set CODEX_API_KEY / OPENAI_API_KEY.",
            Offered: true)
        {
            // UNVERIFIED, so no LoginCommand: the adapter signs in through ACP `authenticate` (ChatGPT in a browser,
            // or an API key) and its README does not say it reads `codex login`'s credentials, nor is `codex` itself
            // necessarily installed beside it. The card shows the adapter's own authMethods instead.
        },

        // Cursor CLI, natively: `agent acp` (cursor.com/docs/cli/acp; zed.dev/acp/agent/cursor). The program is
        // called `agent`, which is why ids and executables are separate.
        new("cursor", "Cursor", "agent", ["acp"],
            "Install the Cursor CLI with `curl https://cursor.com/install -fsS | bash` (it also ships with the Cursor " +
            "app, as ~/.local/bin/agent), then sign in with `agent login` or set CURSOR_API_KEY.",
            Offered: true)
        {
            // Verified: cursor.com/docs/cli/reference/authentication ("agent login"; older docs spell it
            // `cursor-agent login`, which current installs no longer guarantee).
            LoginCommand = "agent login",
        },

        // Legacy mappings, not offered. Gemini CLI is end-of-life — Antigravity (agy) replaced it — but a user who
        // still types `/acp gemini` or set BEAGLE_ACP_COMMAND=gemini keeps a working launch.
        new("gemini", "Gemini CLI", "gemini", ["--experimental-acp"], InstallHint: null, Offered: false),
        new("goose", "Goose", "goose", ["acp"], InstallHint: null, Offered: false),
    ];

    private static readonly IReadOnlyDictionary<string, AcpAgentDefinition> ById =
        Agents.ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, AcpAgentDefinition> ByExecutable =
        Agents.GroupBy(a => a.Executable, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The definition <paramref name="command"/> names — by id (<c>cursor</c>), or by its executable's file name, so a
    /// fully qualified path (<c>/usr/local/bin/opencode</c>) or a <c>.cmd</c> shim resolves the same as the bare
    /// name. Null when unknown.
    /// </summary>
    public static AcpAgentDefinition? Find(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var trimmed = command.Trim();
        if (ById.TryGetValue(trimmed, out var byId)) return byId;

        // Either separator ends a directory, on any host: this is a name match, not a file lookup, and
        // Path.GetFileName on Unix treats '\' as an ordinary character, so a Windows path
        // (C:\tools\opencode.cmd) matched nothing when the resolver ran on a Linux host.
        var name = Path.GetFileNameWithoutExtension(trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..]);
        return ByExecutable.TryGetValue(name, out var byExe) ? byExe : null;
    }

    /// <summary>
    /// The launch for a user's agent command: <paramref name="command"/> is its first word, <paramref name="args"/>
    /// the rest. An agent's id becomes its program; a path or executable name keeps the user's spelling. Arguments
    /// the user gave are authoritative — the registry's are added only when there are none, so an explicit invocation
    /// can always override it (<c>/acp opencode acp</c> is never <c>opencode acp acp</c>).
    /// </summary>
    public static AcpAgentLaunch Resolve(string command, string[] args)
    {
        var agent = Find(command);
        if (agent is null) return new AcpAgentLaunch(command, args, null);

        var named = string.Equals(command.Trim(), agent.Id, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(agent.Id, agent.Executable, StringComparison.OrdinalIgnoreCase);
        var program = named ? agent.Executable : command;
        return new AcpAgentLaunch(program, args.Length > 0 ? args : agent.Args, agent);
    }

    /// <summary>The activation arguments for <paramref name="command"/>, or an empty array (launch bare).</summary>
    public static string[] GetActivationArgs(string command) => Find(command)?.Args ?? [];

    /// <summary>Whether <paramref name="command"/> names an agent this table knows.</summary>
    public static bool IsRegistered(string command) => Find(command) is not null;

    /// <summary>The ids of the built-in agents a user is offered, in order, for help text and error messages.</summary>
    public static IReadOnlyCollection<string> KnownAgents => Agents.Where(a => a.Offered).Select(a => a.Id).ToList();

    /// <summary>
    /// What to tell a user whose host has no <paramref name="command"/>: which agent it is and how to install it, or —
    /// for a command this table does not know — where it must be. Composed for the user; the command is their own text.
    /// </summary>
    public static string NotFoundMessage(string command)
    {
        var agent = Find(command);
        if (agent?.InstallHint is { } hint)
        {
            return $"{agent.DisplayName} ('{agent.Executable}') was not found on the host that runs this session. {hint}";
        }
        return $"The agent command '{command}' was not found on the host that runs this session " +
            "(it must be on that host's PATH, or given as a full path). Built-in ACP agents: " +
            string.Join(", ", KnownAgents) + ".";
    }
}
