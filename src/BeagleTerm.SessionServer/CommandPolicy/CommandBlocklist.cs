using System.IO.Enumeration;

namespace BeagleTerm.SessionServer.CommandPolicy;

/// <summary>One kind of command that is not run unasked.</summary>
/// <param name="What">What it covers, for the user and, in a refusal, for the agent.</param>
/// <param name="Advice">What to do instead: the agent is refused with it. Null: the user is asked.</param>
internal sealed record CommandBlock(string What, string? Advice, Func<CommandPart, bool> Covers);

/// <summary>
/// What is not run unasked while command approval is on (docs/features/command-approval.md, which shows this list to users; keep the two
/// together). It holds against ordinary mistakes and is no sandbox: a script or a program can do all of this unseen.
/// </summary>
internal static class CommandBlocklist
{
    internal static readonly IReadOnlyList<CommandBlock> BuiltIn =
    [
        new("Running a download as a program, such as curl … | sh", "Download it to a file, read the file, then run that file.", p => p.RunsDownload),
        new("Forced git pushes: git push --force, -f or +branch", "Use git push --force-with-lease, which doesn't overwrite work that somebody else pushed.", IsForcePush),
        new("git push --force-with-lease and --mirror", null, p => Git(p) is ("push", var a) && (Has(a, "--mirror") || Has(a, "--force-with-lease"))),
        new("Git commands that discard work or rewrite a repository: reset --hard, clean -f, filter-branch, filter-repo, reflog expire, gc --prune", null, DiscardsInGit),
        new("Deleting folders with what is in them: rm -r, find -delete", null, DeletesFolders),
        new("Running as another user: sudo, su, doas, pkexec", null, p => p.Program is "sudo" or "su" or "doas" or "pkexec" or "run0"),
        new("Publishing packages, images and releases: npm publish, cargo publish, twine upload, docker push, gh release create", null, Publishes),
        new("Shutting down or restarting the computer", null, p => p.Program is "shutdown" or "reboot" or "poweroff" or "halt"),
        new("Changing system services: systemctl, service, launchctl", null, ChangesServices),
    ];

    internal static (string? Command, IReadOnlyList<string> Arguments) Git(CommandPart part) => part.Program == "git" ? After(part.Arguments, "-C", "-c", "--git-dir", "--work-tree", "--namespace", "--exec-path") : (null, []);

    /// <summary>A program's sub-command and what follows it, past the options before it.</summary>
    private static (string? Command, IReadOnlyList<string> Arguments) After(IReadOnlyList<string> arguments, params string[] withValue)
    {
        var at = 0;
        while (at < arguments.Count && arguments[at].StartsWith('-')) at += withValue.Contains(arguments[at]) ? 2 : 1;
        return at < arguments.Count ? (arguments[at], [.. arguments.Skip(at + 1)]) : (null, []);
    }

    private static bool Has(IReadOnlyList<string> arguments, string option) =>
        arguments.TakeWhile(a => a != "--").Any(a => a == option || a.StartsWith(option + "=", StringComparison.Ordinal));

    /// <summary>A single-letter option, alone or with others: <c>-rf</c> has <c>r</c> and <c>f</c>.</summary>
    private static bool HasLetter(IReadOnlyList<string> arguments, params char[] letters) =>
        arguments.TakeWhile(a => a != "--").Any(a => a.Length > 1 && a[0] == '-' && a[1] != '-' && a.IndexOfAny(letters) > 0);

    private static bool IsForcePush(CommandPart part) => Git(part) is ("push", var a)
        && (Has(a, "--force") || HasLetter(a, 'f') || a.Any(r => r.Length > 1 && r[0] == '+'));

    private static bool DiscardsInGit(CommandPart part) => Git(part) switch
    {
        ("reset", var a) => Has(a, "--hard"),
        ("clean", var a) => (Has(a, "--force") || HasLetter(a, 'f')) && !Has(a, "--dry-run") && !HasLetter(a, 'n'),
        ("filter-branch" or "filter-repo", _) => true,
        ("reflog", var a) => a.FirstOrDefault() is "expire" or "delete",
        ("gc", var a) => Has(a, "--prune"),
        // Which git command it is only the shell knows.
        ({ } command, _) => command.Contains(CommandParts.Unknown),
        _ => false,
    };

    private static bool DeletesFolders(CommandPart part) => part.Program switch
    {
        "rm" => Has(part.Arguments, "--recursive") || HasLetter(part.Arguments, 'r', 'R'),
        "find" => part.Arguments.Contains("-delete"),
        _ => false,
    };

    private static bool Publishes(CommandPart part)
    {
        if (Has(part.Arguments, "--dry-run")) return false;
        var (command, rest) = After(part.Arguments, "--context", "-H", "--host", "--config", "-l", "--log-level", "-R", "--repo");
        return part.Program switch
        {
            "npm" or "pnpm" or "yarn" or "bun" or "cargo" or "poetry" or "uv" or "vsce" or "ovsx" => part.Arguments.Contains("publish"),
            "twine" => command == "upload",
            "gem" or "helm" or "docker" or "podman" => command == "push" || command == "image" && rest.FirstOrDefault() == "push" || command == "compose" && rest.Contains("push"),
            "nuget" => command == "push",
            "dotnet" => command == "nuget" && rest.FirstOrDefault() == "push",
            "gh" => command == "release" && rest.FirstOrDefault() == "create",
            _ => false,
        };
    }

    private static readonly HashSet<string> ServiceReads = new(StringComparer.Ordinal)
    {
        "status", "show", "cat", "help", "is-active", "is-enabled", "is-failed", "is-system-running", "list-units", "list-unit-files", "list-timers",
        "list-sockets", "list-jobs", "list-dependencies", "list-machines", "list-paths", "get-default", "show-environment", "list", "print", "blame", "print-disabled",
    };

    private static bool ChangesServices(CommandPart part) => part.Program switch
    {
        "systemctl" => After(part.Arguments, "-H", "--host", "-M", "--machine", "-n", "-o", "-p", "-t") is ({ } command, _) && !ServiceReads.Contains(command),
        "launchctl" => After(part.Arguments) is ({ } command, _) && !ServiceReads.Contains(command),
        "service" => part.Arguments is [_, var command, ..] && command != "status",
        _ => false,
    };
}

/// <summary>
/// One entry of the user's own, written <c>terraform destroy</c> or <c>git push origin main => Open a pull request instead</c>. It covers
/// a command of that program that has the other words in that order, whatever else is between them; <c>*</c> stands for any text in a word.
/// </summary>
internal sealed record OwnBlock(string Line, IReadOnlyList<string> Words, string? Advice)
{
    internal const int MaxChars = 400;
    private const string Arrow = "=>";

    /// <summary>The entry, or a <see cref="FormatException"/> that says what one looks like.</summary>
    public static OwnBlock Parse(string line)
    {
        line = line.Trim();
        if (line.Length > MaxChars) throw new FormatException($"an entry has at most {MaxChars} characters");
        if (line.Any(char.IsControl)) throw new FormatException("an entry is one line of plain text");
        var arrow = line.IndexOf(Arrow, StringComparison.Ordinal);
        var words = (arrow < 0 ? line : line[..arrow]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var advice = arrow < 0 ? null : line[(arrow + Arrow.Length)..].Trim();
        if (words.Length == 0 || advice is "") throw new FormatException("an entry is a command, such as  git push origin main, and may have  => what to do instead  after it");
        return new OwnBlock(line, words, advice);
    }

    public CommandBlock ToBlock() => new(string.Join(' ', Words), Advice, Covers);

    private bool Covers(CommandPart part)
    {
        if (!FileSystemName.MatchesSimpleExpression(Words[0].AsSpan(Words[0].LastIndexOf('/') + 1), part.Program)) return false;
        var at = 1;
        foreach (var argument in part.Arguments)
            if (at < Words.Count && Fits(Words[at], argument)) at++;
        return at == Words.Count;
    }

    private static bool Fits(string word, string argument)
    {
        // What only the shell knows may be the word; an option is hardly ever in a variable.
        if (argument.Contains(CommandParts.Unknown))
            return !(word.StartsWith('-') && argument[0] == CommandParts.Unknown)
                && FileSystemName.MatchesSimpleExpression(argument.Replace(CommandParts.Unknown, '*'), word, ignoreCase: false);
        return FileSystemName.MatchesSimpleExpression(word, argument, ignoreCase: false)
            || word.StartsWith("--", StringComparison.Ordinal) && argument.StartsWith(word + "=", StringComparison.Ordinal);
    }
}
