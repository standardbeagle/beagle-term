using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.SessionServer.StateSummary;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What the screen of an agent that has not begun waits for. Stored by name (<see cref="BacklogBegin"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogStartPage>))]
internal enum BacklogStartPage
{
    /// <summary>A page this build does not know: its last lines are quoted.</summary>
    Other,
    FirstRun,
    Trust,
    SignIn,
    Limit,
}

/// <summary>
/// What an agent that has not begun waits for, read off its screen. It only names the page: whether an agent has begun is never read
/// from a screen (<see cref="BacklogBegin"/>), so a first page of a later version is quoted and not missed.
/// </summary>
/// <param name="Text">The end of a sentence about the agent: "it asks whether …".</param>
internal sealed partial record BacklogStartScreen(BacklogStartPage Page, string Text)
{
    /// <summary>How much of a screen is read for this.</summary>
    internal const int Lines = 32;
    private const int QuotedLines = 4;
    private const int MaxQuotedChars = 90;

    [GeneratedRegex(@"choose the text style|let.s get started", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirstRunWords();

    [GeneratedRegex(@"trust (?:the contents of )?(?:this|the files in this) (?:folder|repository|project|directory|workspace)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrustWords();

    [GeneratedRegex(@"not (?:logged|signed) in|run /login|select login method", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SignInWords();

    internal static BacklogStartScreen Read(string? screen)
    {
        if (string.IsNullOrWhiteSpace(screen)) return new(BacklogStartPage.Other, "its screen is empty");
        // The lowest line that says something known is the page it is at now.
        foreach (var line in screen.Split('\n').Reverse())
        {
            if (ClaudeAccountRules.SaysLimit(line)) return new(BacklogStartPage.Limit, "its account's usage limit is used up");
            if (SignInWords().IsMatch(line)) return new(BacklogStartPage.SignIn, "it is not signed in");
            if (TrustWords().IsMatch(line)) return new(BacklogStartPage.Trust, "it asks whether to trust its folder");
            if (FirstRunWords().IsMatch(line)) return new(BacklogStartPage.FirstRun, "it stands at its first-run page");
        }
        return new(BacklogStartPage.Other, $"its screen says “{Quote(screen)}”");
    }

    /// <summary>Its last lines, without secrets. Redacted whole, before a cut could make half a secret unknown.</summary>
    private static string Quote(string screen) =>
        string.Join(" / ", ScreenRedactor.Redact(ProcessTokens.Redact(screen)).Split('\n').Select(Plain).Where(l => l.Any(char.IsLetterOrDigit))
            .TakeLast(QuotedLines).Select(l => l.Length <= MaxQuotedChars ? l : l[..(MaxQuotedChars - 1)].TrimEnd() + "…"));

    /// <summary>One line without what would be markup in a notice.</summary>
    private static string Plain(string line) => new string([.. line.Where(c => !char.IsControl(c) && c is not ('`' or '<' or '>' or '[' or ']' or '*'))]).Trim();
}
