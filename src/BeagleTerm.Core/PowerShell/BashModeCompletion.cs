using BeagleTerm.PowerShell.Types;
using PsBash.Core;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Tab completion of a path in a bash-mode command line: ps-bash's <see cref="BashPathCompletion"/> (readline's
/// filename completion), in the bar's completion shape.
///
/// <para>
/// Why not <c>TabExpansion2</c>: it reads the line as PowerShell, so it quotes a name with spaces <c>'./my dir'</c>, gives a
/// directory no trailing <c>/</c>, and cannot read a bash word back (<c>my\ dir/</c> is two PowerShell tokens). The
/// bash line is answered with bash's own reading of it. A word that is not a path (a command name, a flag, a variable)
/// is not answered here: <see cref="TryComplete"/> says so and the caller asks the runspace, as in PowerShell mode.
/// </para>
/// <para>
/// Pure filesystem work against the session's tracked cwd: it never touches the runspace, so a path completes while a
/// command holds it, and nothing queues behind the session's chain.
/// </para>
/// </summary>
public static class BashModeCompletion
{
    /// <summary>The most paths offered. A directory with more is listed this far; typing narrows it.</summary>
    public const int MaxItems = 200;

    /// <summary>
    /// Completes the word at <paramref name="cursor"/> when it is a path. <c>Handled</c> is false for any other word (the
    /// caller's completers own it); when true, <c>Result</c> is the answer, null for a path with no match.
    /// </summary>
    public static (bool Handled, TabCompletionResult? Result) TryComplete(string input, int cursorPosition, string cwd,
        string? home)
    {
        if (string.IsNullOrEmpty(input) || cursorPosition < 0 || cursorPosition > input.Length || string.IsNullOrEmpty(cwd))
            return (false, null);

        BashPathCompletions? paths;
        try
        {
            paths = BashPathCompletion.Complete(input, cursorPosition, cwd, home, MaxItems);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return (false, null);
        }
        if (paths is null) return (false, null);
        if (paths.Candidates.Count == 0) return (true, null);

        return (true, new TabCompletionResult
        {
            ReplacementIndex = paths.ReplacementIndex,
            ReplacementLength = paths.ReplacementLength,
            Completions = paths.Candidates.Select(c => new TabCompletionItem
            {
                CompletionText = c.CompletionText,
                ListItemText = c.ListItemText,
                ResultType = c.IsDirectory ? "providerContainer" : "providerItem",
                ToolTip = c.CompletionText.TrimEnd(),
            }).ToList(),
        });
    }

    /// <summary>What <c>~</c> means for a session on this host: its <c>HOME</c>, else the account's profile directory.</summary>
    public static string? HomeFor(string? sessionHome)
        => !string.IsNullOrEmpty(sessionHome) ? sessionHome
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? profile : null;
}
