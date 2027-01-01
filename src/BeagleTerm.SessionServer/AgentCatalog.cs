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
        /// <summary>Names its process gives itself once it runs, where they are not <see cref="Program"/>.</summary>
        public string[] ProcessNames { get; init; } = [];

        /// <summary>
        /// Unrelated programs have this name as well, so the name alone does not say that it runs: its process must show
        /// that it is the agent (<see cref="AgentProcessDetector.Match"/>).
        /// </summary>
        public bool SharesName { get; init; }

        /// <summary>
        /// Packages that hold it under another name than <see cref="Program"/>: without their scope, or with it where the rest
        /// says nothing (<c>@ampcode/cli</c>).
        /// </summary>
        public string[] Packages { get; init; } = [];

        /// <summary>Titles beside <see cref="Program"/> and <see cref="Name"/> that name only the product.</summary>
        public string[] ProductTitles { get; init; } = [];

        /// <summary>The <c>app</c> its own program-status records (OSC 7501) carry.</summary>
        public string[] StatusApps { get; init; } = [];

        /// <summary>It writes such records, and by which <c>app</c> could not be found out.</summary>
        public bool StatusAppUnknown { get; init; }

        /// <summary>Its hook reports its background tasks, so it may close the records it opened for them (<see cref="AgentStatusApps.For"/>).</summary>
        public bool HookReportsTasks { get; init; }

        /// <summary>
        /// How its screen is read; null for an agent without prompt rules, which reports working and idle from how recently
        /// it wrote and never needs-input.
        /// </summary>
        public ActivityClassifier.ScreenReading? Screen { get; init; }

        /// <summary>
        /// It always draws an input box the daemon can read (<see cref="ActivityClassifier.ShowsInputBox"/>) while it takes a
        /// line, so a screen without one shows something else, where an Enter would choose: nothing is typed then.
        /// </summary>
        public bool DrawsInputBox { get; init; }
    }

    /// <summary>Every agent that is a command on PATH, in the order the start page offers them.</summary>
    public static IReadOnlyList<Agent> All { get; } =
    [
        new("claude", "Claude Code")
        {
            Packages = ["claude-code"], StatusApps = ["claude-code", "claude"], HookReportsTasks = true,
            Screen = ActivityClassifier.ClaudeScreen, DrawsInputBox = true,
        },
        // Google Antigravity's CLI. It reports its own state over OSC 7501, which outranks any screen reading.
        new("agy", "Antigravity") { StatusApps = [AgentStatusApps.Agy] },
        new("codex", "Codex") { ProductTitles = ["openai codex"], StatusApps = ["codex"], Screen = ActivityClassifier.CodexScreen },
        new("copilot", "Copilot") { ProductTitles = ["github copilot"], StatusApps = ["copilot"] },
        new("gemini", "Gemini CLI") { Packages = ["gemini-cli"], Screen = ActivityClassifier.GeminiScreen },
        // Reports its state from 2.1.0 on; 1.x is read off its screen.
        new("opencode", "opencode") { Packages = ["opencode-ai", "@opencode/cli"], StatusApps = ["opencode"], Screen = ActivityClassifier.OpencodeScreen },
        new("aider", "Aider"),
        new("amp", "Amp") { Packages = ["@ampcode/cli"], StatusAppUnknown = true },
        new("goose", "Goose") { StatusApps = ["goose"] },
        new("kimi", "Kimi") { ProcessNames = ["kimi-code"], Packages = ["kimi-code"], StatusApps = ["kimi-code"] },
        new("crush", "Crush") { StatusApps = ["crush"] },
        new("cursor-agent", "Cursor Agent"),
        new("qwen", "Qwen Code") { Packages = ["qwen-code"], StatusApps = ["qwen-code"] },
        new("droid", "Factory Droid") { ProductTitles = ["droid", "factory"], Packages = ["@factory/cli"], StatusAppUnknown = true },
        new("pi", "Pi") { SharesName = true, Packages = ["pi-coding-agent"], StatusApps = ["pi"] },
        new("atomic", "Atomic") { SharesName = true, Packages = ["@bastani/atomic"], StatusApps = ["atomic"] },
        new("kiro-cli", "Kiro") { ProductTitles = ["kiro cli"], ProcessNames = ["kiro-cli-chat"], StatusApps = ["kiro-cli"] },
    ];

    /// <summary>What an agent chat over ACP is called when its agent is not known: no program, so not in <see cref="All"/>.</summary>
    public static Agent AcpChat { get; } = new("acp", "ACP agent");

    private static readonly Dictionary<string, Agent> ByProgram =
        All.SelectMany(a => a.ProcessNames.Prepend(a.Program).Select(p => (p, a))).ToDictionary(x => x.p, x => x.a, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, Agent> ByPackage =
        All.SelectMany(a => a.Packages.Select(p => (p, a))).ToDictionary(x => x.p, x => x.a, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The agent whose executable is <paramref name="program"/>, in any case; null for any other program. One that
    /// <see cref="Agent.SharesName"/> may be another program: see <see cref="Named"/>.
    /// </summary>
    public static Agent? Find(string? program) => program is not null && ByProgram.TryGetValue(program, out var agent) ? agent : null;

    /// <summary>The agent <paramref name="program"/> can only be; null for a name that other programs have too.</summary>
    public static Agent? Named(string? program) => Find(program) is { SharesName: false } agent ? agent : null;

    /// <summary>The agent whose package, under another name, is a directory of this path or the name of this package (each part without its version).</summary>
    public static Agent? OfPackage(IReadOnlyList<string> parts)
    {
        for (var i = 0; i < parts.Count; i++)
            if (ByPackage.GetValueOrDefault(parts[i]) is { } agent
                || i > 0 && parts[i - 1].StartsWith('@') && ByPackage.TryGetValue($"{parts[i - 1]}/{parts[i]}", out agent))
                return agent;
        return null;
    }
}
