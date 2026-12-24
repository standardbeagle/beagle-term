using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.SessionServer.StateSummary;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Shutdown;

/// <summary>
/// A command line as the restart record may keep it on disk: the program, and its arguments only when nothing in them looks
/// like a secret. A withheld line is still named, so the user is told what ran; it cannot be offered to run again.
/// </summary>
internal sealed partial record RestartCommandLine
{
    /// <summary>The program's short name (<c>npm</c>), never a path or an argument.</summary>
    public required string Program { get; init; }
    /// <summary>The whole command, program first; null when it is withheld.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Argv { get; init; }

    internal const int MaxChars = 4096;
    internal const int MaxArgs = 256;
    private const int MaxProgramChars = 64;

    /// <summary>The line of <paramref name="argv"/> (program first), or null when there is none.</summary>
    internal static RestartCommandLine? Of(IReadOnlyList<string>? argv)
    {
        if (argv is null || argv.Count == 0 || string.IsNullOrWhiteSpace(argv[0])) return null;
        argv = AsTyped(argv);
        var program = ActivityClassifier.ProgramName(argv[0]) ?? "";
        // A program that is a secret, or an assignment standing in for one, is named by nothing at all.
        if (program.Length is 0 or > MaxProgramChars || program.Contains('=') || ScreenRedactor.HoldsCredential(program)) return null;
        return new() { Program = program, Argv = MayBeKept(program, argv) ? [.. argv] : null };
    }

    internal RestartCommandLine WithoutArguments() => this with { Argv = null };

    /// <summary>
    /// The words a person types for a program its own script starts through an interpreter: <c>npm run dev</c> runs as
    /// <c>node …/npm-cli.js run dev</c>, or (npm renames itself) as the single word <c>npm run dev</c>.
    /// </summary>
    private static IReadOnlyList<string> AsTyped(IReadOnlyList<string> argv)
    {
        if (argv.Count == 1 && !Path.IsPathRooted(argv[0]) && argv[0].Contains(' '))
            return argv[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (argv.Count < 2 || ActivityClassifier.ProgramName(argv[0])?.ToLowerInvariant() is not ("node" or "nodejs")) return argv;
        var script = argv[1].Replace('\\', '/').Split('/')[^1];
        return PackageRunner().Match(script) is { Success: true } m ? [m.Groups[1].Value, .. argv.Skip(2)] : argv;
    }

    [GeneratedRegex(@"^(npm|npx|pnpm|pnpx|yarn)(?:-cli)?(?:\.c?js)?$")]
    private static partial Regex PackageRunner();

    /// <summary>
    /// Stricter than what may be shown: this is a file. Beyond the shapes the daemon knows as credentials, a value given to
    /// an option (or assigned to a variable) with a secret's name is one, however short it is.
    /// </summary>
    private static bool MayBeKept(string program, IReadOnlyList<string> argv)
    {
        if (argv.Count > MaxArgs || argv.Sum(a => (long)a.Length + 1) > MaxChars) return false;
        if (argv.Any(a => a.Any(char.IsControl)) || ScreenRedactor.HoldsCredential(string.Join(' ', argv))) return false;
        var lower = program.ToLowerInvariant();
        for (var i = 1; i < argv.Count; i++)
        {
            var a = argv[i];
            if (ScreenRedactor.HoldsCredential(a) || SecretName().IsMatch(a)) return false;
            var value = i + 1 < argv.Count ? argv[i + 1] : "";
            // curl -u name:password, and its like.
            if (a is "-u" or "-U" or "--user" or "--proxy-user" && value.Contains(':') || a.StartsWith("-u", StringComparison.Ordinal) && a.Contains(':')) return false;
            if (lower is "curl" or "wget" or "http" or "https" or "xh" && a.Contains("authorization", StringComparison.OrdinalIgnoreCase)) return false;
            if (a.StartsWith("-p", StringComparison.Ordinal) && (lower.StartsWith("mysql", StringComparison.Ordinal) || lower.StartsWith("mariadb", StringComparison.Ordinal) || lower == "sshpass")) return false;
            if (a == "-a" && lower == "redis-cli") return false;
        }
        return true;
    }

    /// <summary>An option or an assignment whose name says secret: <c>--db-password</c>, <c>/token:x</c>, <c>API_KEY=x</c>.</summary>
    [GeneratedRegex(@"(?i)^(?:(?:--?|/)[\w.\-]*(?:pass(?:word|wd|phrase)?|pwd|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|credentials?|auth)(?:[=:].*)?$|[\w.\-:]*(?:pass(?:word|wd|phrase)?|pwd|secret|token|api[_\-]?key|access[_\-]?key|private[_\-]?key|credentials?)[\w.\-]*=)")]
    private static partial Regex SecretName();

    /// <summary>A name or a folder as the record may keep it: null when it holds a secret or is too long to be one.</summary>
    internal static string? Text(string? text, int max) =>
        text is { Length: > 0 } && text.Length <= max && !text.Any(char.IsControl) && !SecretText.ContainsHeldValue(text)
            && !ScreenRedactor.HoldsCredential(text) ? text : null;
}
