namespace BeagleTerm.SessionServer;

/// <summary>
/// The agent CLIs this daemon knows, one entry each: THE list of their names. Whether a program is an agent
/// (<see cref="ActivityClassifier.IsAgentProgram"/>), what a person calls it (<see cref="TerminalNaming.AgentName"/>), which
/// package starts it (<see cref="Secrets.AgentStart"/>), whose program-status records it writes (<see cref="AgentStatusApps"/>)
/// and how its screen is read are all looked up here. Adding an agent is one entry. Its colour and mark are the window's
/// (<c>dock-identity.ts</c>), which must use the same words for it.
/// </summary>
internal static class AgentCatalog
{
    /// <param name="Program">The executable's name, without directory or extension: the agent's key everywhere.</param>
    /// <param name="Name">What a person calls it: exactly the dock's label (<c>terminal-descriptor.test.ts</c> compares them).</param>
    internal sealed record Agent(string Program, string Name)
    {
        /// <summary>Packages, without their scope, that hold it under another name than <see cref="Program"/>.</summary>
        public string[] Packages { get; init; } = [];

        /// <summary>Titles beside <see cref="Program"/> and <see cref="Name"/> that name only the product.</summary>
        public string[] ProductTitles { get; init; } = [];

        /// <summary>The <c>app</c> its own program-status records (OSC 7501) carry.</summary>
        public string[] StatusApps { get; init; } = [];

        /// <summary>Its hook reports its background tasks, so it may close the records it opened for them (<see cref="AgentStatusApps.For"/>).</summary>
        public bool HookReportsTasks { get; init; }

        /// <summary>
        /// How its screen is read; null for an agent without prompt rules, which reports working and idle from how recently
        /// it wrote and never needs-input.
        /// </summary>
        public ActivityClassifier.ScreenReading? Screen { get; init; }
    }

    /// <summary>Every agent that is a command on PATH, in the order the start page offers them.</summary>
    public static IReadOnlyList<Agent> All { get; } =
    [
        new("claude", "Claude Code")
        {
            Packages = ["claude-code"], StatusApps = ["claude-code", "claude"], HookReportsTasks = true,
            Screen = ActivityClassifier.ClaudeScreen,
        },
        // Google Antigravity's CLI. It reports its own state over OSC 7501, which outranks any screen reading.
        new("agy", "Antigravity") { StatusApps = [AgentStatusApps.Agy] },
        new("codex", "Codex") { ProductTitles = ["openai codex"], Screen = ActivityClassifier.CodexScreen },
        new("copilot", "Copilot") { ProductTitles = ["github copilot"] },
        new("gemini", "Gemini CLI") { Packages = ["gemini-cli"], Screen = ActivityClassifier.GeminiScreen },
        new("opencode", "opencode"),
        new("aider", "Aider"),
        new("amp", "Amp"),
        new("goose", "Goose"),
        new("kimi", "Kimi"),
        new("crush", "Crush"),
        new("cursor-agent", "Cursor Agent"),
        new("qwen", "Qwen Code") { Packages = ["qwen-code"] },
    ];

    /// <summary>What an agent chat over ACP is called when its agent is not known: no program, so not in <see cref="All"/>.</summary>
    public static Agent AcpChat { get; } = new("acp", "ACP agent");

    private static readonly Dictionary<string, Agent> ByProgram = All.ToDictionary(a => a.Program, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, Agent> ByPackage =
        All.SelectMany(a => a.Packages.Select(p => (p, a))).ToDictionary(x => x.p, x => x.a, StringComparer.OrdinalIgnoreCase);

    /// <summary>The agent whose executable is <paramref name="program"/>, in any case; null for any other program.</summary>
    public static Agent? Find(string? program) => program is not null && ByProgram.TryGetValue(program, out var agent) ? agent : null;

    /// <summary>The agent a package without its scope and version (<c>claude-code</c>) holds under another name.</summary>
    public static Agent? OfPackage(string package) => ByPackage.GetValueOrDefault(package);
}
