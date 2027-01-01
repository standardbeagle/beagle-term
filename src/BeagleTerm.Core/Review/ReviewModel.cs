namespace BeagleTerm.Review;

/// <summary>What an agent asks to do, as the reviewer sees it. Built from the request's own fields by an adapter per
/// protocol (<c>AcpReviewAdapter</c> for <c>/acp</c>), so the reviewer knows nothing of ACP, Claude or the phone.</summary>
public enum ReviewAction { Read, Search, Edit, Delete, Move, Execute, Fetch, Tool, Unknown }

/// <summary>Which shell a command line is written for: the host's. It decides which strict reader is used.</summary>
public enum ReviewShell { Posix, Windows }

public sealed record ReviewRequest
{
    public required ReviewAction Action { get; init; }
    /// <summary>The full command line, when the agent sent one string. Never its title or its description.</summary>
    public string? CommandLine { get; init; }
    /// <summary>The command as an argv, when the agent sent that.</summary>
    public IReadOnlyList<string>? Argv { get; init; }
    /// <summary>The directory the action runs in: the request's own, else the chat's.</summary>
    public required string Cwd { get; init; }
    /// <summary>Every path the request names, wherever it names it.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];
    /// <summary>The tool's machine name, for a tool that is neither a file nor a command.</summary>
    public string? ToolName { get; init; }
    /// <summary>What the tool is called with, as the agent wrote it; null when it did not say.</summary>
    public string? ToolInput { get; init; }
    /// <summary>Why the adapter could not read the request fully; the user is then asked, with this reason.</summary>
    public string? Unreadable { get; init; }
}

/// <summary>What the host knows about the project, beside the request.</summary>
public sealed record ReviewFacts
{
    public required string ChatCwd { get; init; }
    public ReviewShell Shell { get; init; } = OperatingSystem.IsWindows() ? ReviewShell.Windows : ReviewShell.Posix;
    /// <summary>Files the agent was seen to write in this chat, with or without asking. Null: too many to keep.</summary>
    public IReadOnlyCollection<string>? EditedByAgent { get; init; } = [];
    /// <summary>The user's standing answer for a fingerprint, or null.</summary>
    public Func<string, ReviewRuleAnswer?>? RuleFor { get; init; }
}

public enum ReviewRuleAnswer { Allow, Ask }

/// <summary>Why a request is put to the user. <see cref="Risky"/> is on the "ask the user" list and nothing but the
/// user's own rule may answer it; <see cref="Unclear"/> is what the reviewer does not know.</summary>
public enum ReviewAskKind { None, Unclear, Risky }

/// <summary>
/// The reviewer's answer: allow, or ask the user. There is no "deny" — nothing is refused without the user seeing it.
/// </summary>
/// <param name="Reason">A short sentence fragment for the chat: "runs the project's tests".</param>
/// <param name="Fingerprint">What a standing answer is kept under, exactly this request; null when it cannot be one
/// (the request was not fully read, so "the same request" has no meaning).</param>
/// <param name="Subject">The fingerprint in words, for the Settings list.</param>
public sealed record ReviewVerdict(bool Allow, string Reason, ReviewAskKind Kind, string? Fingerprint = null, string? Subject = null, bool ByRule = false)
{
    internal static ReviewVerdict Allowed(string reason) => new(true, reason, ReviewAskKind.None);
    internal static ReviewVerdict Risky(string reason) => new(false, reason, ReviewAskKind.Risky);
    internal static ReviewVerdict Unclear(string reason) => new(false, reason, ReviewAskKind.Unclear);
}
