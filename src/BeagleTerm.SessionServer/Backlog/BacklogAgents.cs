namespace BeagleTerm.SessionServer.Backlog;

/// <summary>The agent CLIs a backlog item may start, the models and efforts each is known to take, and the argv it is started with.</summary>
internal static class BacklogAgents
{
    public const string Claude = "claude";
    public const string Agy = "agy";

    public static readonly IReadOnlyList<string> All = [Claude, Agy];

    public static bool IsValid(string? a) => a is not null && All.Contains(a);

    /// <summary>
    /// What <c>--model</c> takes: Claude Code's names for its latest models, and what <c>agy models</c> lists (1.6.4). A CLI refuses a
    /// name it does not know by ending at once, so a wrong one is refused here, when the item is added.
    /// </summary>
    public static IReadOnlyList<string> ModelsOf(string agent) => agent == Agy ? AgyModels : ClaudeModels;

    /// <summary>What <c>--effort</c> takes. For agy only those that every model of its has; a model's name says the effort already.</summary>
    public static IReadOnlyList<string> EffortsOf(string agent) => agent == Agy ? AgyEfforts : ClaudeEfforts;

    private static readonly string[] ClaudeModels = ["fable", "opus", "sonnet", "haiku"];
    private static readonly string[] ClaudeEfforts = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] AgyEfforts = ["low", "medium", "high"];
    private static readonly string[] AgyModels =
    [
        "gemini-4-neon-low", "gemini-4-neon-medium", "gemini-4-neon-high", "gemini-4-neon-xhigh",
        "gemini-helium-low", "gemini-helium-medium", "gemini-helium-high", "gemini-helium-xhigh",
        "gemini-4-carbon-low", "gemini-4-carbon-medium", "gemini-4-carbon-high",
        "gemini-4-hydrogen-low", "gemini-4-hydrogen-medium", "gemini-4-hydrogen-high", "gemini-4-hydrogen-xhigh",
        "claude-opus-5-5-low", "claude-opus-5-5-medium", "claude-opus-5-5-high",
        "claude-sonnet-5-5-low", "claude-sonnet-5-5-medium", "claude-sonnet-5-5-high",
    ];

    /// <summary>Why this agent can't be started like this, in the user's words; null when it can. No agent: the backlog picks one, so a model or effort can't be named.</summary>
    public static string? Problem(string? agent, string? model, string? effort)
    {
        if (agent is null) return model is null && effort is null ? null : "Choose the agent first: a model or an effort is one agent's own";
        if (!IsValid(agent)) return "The agent must be claude or agy";
        if (model is not null && !ModelsOf(agent!).Contains(model))
            return $"{agent} has no such model here. It takes: {string.Join(", ", ModelsOf(agent!))}";
        if (effort is null) return null;
        if (!EffortsOf(agent!).Contains(effort)) return $"The effort for {agent} is one of: {string.Join(", ", EffortsOf(agent!))}";
        // agy ends at once when the two differ.
        return agent == Agy && model is not null ? "The name of an agy model says its effort; give one or the other" : null;
    }

    /// <summary>
    /// The program and arguments, each CLI's way of opening an INTERACTIVE session with a first prompt, so the started
    /// terminal is an ordinary agent session the user can answer and continue: <c>claude "&lt;prompt&gt;"</c> (a positional
    /// prompt), <c>agy -i "&lt;prompt&gt;"</c> (<c>--prompt-interactive</c>; agy's <c>-p</c> is non-interactive print mode).
    /// With no prompt, the CLI alone: an interactive session at its own prompt.
    /// </summary>
    /// <param name="ownFolder">The worktree this server made for the item, or null when it works in the checkout.</param>
    /// <param name="autoRules">With <see cref="AgyAutoRules"/>: it asks only before what is risky. Only in <paramref name="ownFolder"/>, and only
    /// agy. Claude has no option to trust a folder: <see cref="ClaudeWorktreeTrust"/>.</param>
    /// <param name="agySettings">The user's own settings file of agy, whose rules stay in force beside those.</param>
    public static (string Command, string[] Args) Argv(string agent, string prompt, string? model = null, string? effort = null,
        string? ownFolder = null, bool autoRules = false, string? agySettings = null)
    {
        var args = new List<string>();
        if (model is not null) args.AddRange(["--model", model]);
        if (effort is not null) args.AddRange(["--effort", effort]);
        var hasPrompt = !string.IsNullOrWhiteSpace(prompt);
        if (hasPrompt) prompt = AsText(agent, prompt);
        if (agent != Agy)
        {
            if (hasPrompt) args.Add(prompt);
            return (Claude, [.. args]);
        }
        if (ownFolder is not null)
        {
            // agy asks for every folder it does not know, whatever folder that is in, and this one was made a moment ago. For
            // this session only: agy saves nothing of it.
            args.AddRange(["--settings", AgyAutoRules.Settings(ownFolder, autoRules, agySettings, OperatingSystem.IsWindows())]);
        }
        if (hasPrompt) args.AddRange(["-i", prompt]);
        return (Agy, [.. args]);
    }

    /// <summary>
    /// The arguments that go on with a conversation that has ended, as the item remembers it (<see cref="BacklogItem.Conversation"/>); null when
    /// that can't be done. Only claude can be told which: agy names no conversation to BeagleTerm.
    /// </summary>
    public static (string Command, string[] Args, string SessionId)? ResumeArgv(BacklogItem item)
    {
        if (item.Agent != Claude || ConversationFollow.ClaudeSessionOf(item.Conversation) is not { } session) return null;
        var (command, args) = Argv(Claude, "", item.Model, item.Effort);
        return ClaudeResumeArgv.Build([command, .. args], session, keepPrint: false) is { Count: > 0 } argv ? (argv[0], [.. argv.Skip(1)], session) : null;
    }

    /// <summary>
    /// The prompt as words to the agent. Both CLIs take a first <c>/</c> for one of their commands and a first <c>!</c> for a shell
    /// command, and claude, whose prompt has no flag in front, a first <c>-</c> for an option: "/claude chat: …" was answered as a
    /// command that is not there, and its agent never worked. A first <c>#</c> or <c>@</c> is read as text.
    /// </summary>
    private static string AsText(string agent, string prompt) =>
        prompt.TrimStart()[0] is '/' or '!' || (agent != Agy && prompt.TrimStart()[0] == '-') ? "Task: " + prompt.TrimStart() : prompt;
}
