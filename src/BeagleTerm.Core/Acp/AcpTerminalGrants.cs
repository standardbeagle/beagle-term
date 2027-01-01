using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// Which <c>terminal/create</c> requests the user has already approved, through the agent's own
/// <c>session/request_permission</c> for the tool call that runs them.
///
/// <para>
/// An agent that uses client terminals asks permission for an <c>execute</c> tool call FIRST and then
/// creates its terminal; asking again for the terminal would be the same question twice. So an allowed
/// request is recorded here and the terminal consumes it — but only when the terminal is provably what
/// the user was shown and allowed. Anything else is asked about, naming what will really run
/// (<see cref="AcpTerminalCommandLine.Question"/>).
/// </para>
/// <para>
/// <b>Provably the same</b> means:
/// <list type="bullet">
/// <item>The same thing starts: the approved command and the terminal's are each resolved to the program
/// and arguments that would be started (<see cref="AcpTerminalCommandLine.Launch"/>), and those are equal,
/// argument by argument. A command line is never unquoted, split or re-joined to make it match:
/// <c>echo 'x; git push'</c> and <c>echo x; git push</c> are different commands.</item>
/// <item>The user saw it: the prompt shows the request's title and nothing else, so the title must be
/// the command (bare, in backticks, or after "Run " or "$ "). An approval of "List files" covers no terminal, whatever its raw input said.</item>
/// <item>It runs in the chat's own folder, and the request named no other. The prompt says no folder.</item>
/// <item>It changes no environment variable. The prompt names none.</item>
/// </list>
/// </para>
/// <para>
/// One approval covers one terminal, once, in the turn it was asked in. That includes an "always allow":
/// what the agent takes it to mean for its own tool calls is the agent's business, but each terminal here
/// is started on an answer about that terminal.
/// </para>
/// </summary>
public sealed class AcpTerminalGrants
{
    /// <summary>A grant not used within this long is dropped even if its turn has not ended.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>The most grants kept; the oldest go first. An agent cannot make this grow by asking.</summary>
    public const int MaxGrants = 64;

    private readonly object _lock = new();
    private readonly List<Grant> _grants = new();
    private long _turn;

    /// <summary>The turn now: read when a question is ASKED and handed to <see cref="Observe"/> with its answer.</summary>
    public long Turn { get { lock (_lock) return _turn; } }

    /// <summary>
    /// Records the answer to one <c>session/request_permission</c>, asked in <paramref name="turn"/>: a grant
    /// when an allow option was chosen for an <c>execute</c> tool call whose command the prompt showed.
    /// Anything else — an answer that came after its turn ended included — records nothing.
    /// </summary>
    public void Observe(JsonElement? request, object? answer, long turn, string chatCwd, DateTime now)
    {
        if (request is not { ValueKind: JsonValueKind.Object } req) return;
        if (!req.TryGetProperty("toolCall", out var toolCall) || toolCall.ValueKind != JsonValueKind.Object) return;
        if (Str(toolCall, "kind") != "execute") return;
        if (AcpTerminalCommandLine.SelectedOption(answer) is not { } optionId || !IsAllow(req, optionId)) return;
        if (ShownLaunch(toolCall, chatCwd) is not { } launch) return;

        lock (_lock)
        {
            if (turn != _turn) return;
            _grants.Add(new Grant(launch, now));
            if (_grants.Count > MaxGrants) _grants.RemoveAt(0);
        }
    }

    /// <summary>Whether <paramref name="spec"/> is exactly what a grant of this turn approved; the grant is used up.</summary>
    public bool TryConsume(AcpTerminalSpec spec, string chatCwd, DateTime now)
    {
        if (spec.Env.Count > 0 || !SameFolder(spec.Cwd, chatCwd)) return false;
        var launch = Launch(spec.Command, spec.Args);
        lock (_lock)
        {
            _grants.RemoveAll(g => now - g.At > Lifetime);
            var i = _grants.FindIndex(g => g.Launch.SequenceEqual(launch, StringComparer.Ordinal));
            if (i < 0) return false;
            _grants.RemoveAt(i);
            return true;
        }
    }

    /// <summary>A turn began or ended: every grant goes, and answers to questions asked before it count for nothing.</summary>
    public void EndTurn()
    {
        lock (_lock)
        {
            _turn++;
            _grants.Clear();
        }
    }

    /// <summary>
    /// Whether two folders are the same, compared as written: no <c>..</c> or link is resolved, since the
    /// host follows links first and <c>link/..</c> is not the folder it reads as. Unequal only means asking.
    /// </summary>
    internal static bool SameFolder(string a, string b)
        => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

    /// <summary>What the approved call would start, or null when its request does not say, or the prompt did not show it.</summary>
    private static string[]? ShownLaunch(JsonElement toolCall, string chatCwd)
    {
        if (!toolCall.TryGetProperty("rawInput", out var raw) || raw.ValueKind != JsonValueKind.Object) return null;

        // A request that names a folder must name the chat's: the prompt did not show another.
        foreach (var name in new[] { "cwd", "Cwd", "workdir", "working_directory", "workingDirectory" })
            if (raw.TryGetProperty(name, out var cwd) && cwd.ValueKind != JsonValueKind.Null
                && (cwd.ValueKind != JsonValueKind.String || !SameFolder(cwd.GetString()!, chatCwd))) return null;

        if (CommandOf(raw) is not { } named || named.LoneWord) return null;
        var shown = AcpTerminalCommandLine.Display(named.Command, named.Args);
        return Str(toolCall, "title") is { } title
            && (title == shown || title == $"`{shown}`" || title == $"Run {shown}" || title == $"Run `{shown}`" || title == $"$ {shown}")
            ? Launch(named.Command, named.Args)
            : null;
    }

    /// <summary>The command a request names: a string (with <c>args</c> when given), or a program-and-arguments array. <c>LoneWord</c>: an array of the program alone, which no grant is made from.</summary>
    internal static (string Command, string[] Args, bool LoneWord)? CommandOf(JsonElement raw)
    {
        // codex-acp and Claude's adapter say `command`; agy says `CommandLine`; some say `cmd`.
        foreach (var name in new[] { "command", "CommandLine", "commandLine", "cmd" })
        {
            if (!raw.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) continue;
            string[]? args = [];
            if (raw.TryGetProperty("args", out var a) && a.ValueKind != JsonValueKind.Null) args = Strings(a);
            if (args is null) return null;
            if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return (s, args, false);
            if (args.Length == 0 && Strings(v) is { Length: > 0 } argv) return (argv[0], argv[1..], argv.Length == 1);
            return null;
        }
        return null;
    }

    /// <summary>An array of strings, or null when it is anything else (an element that is not a string included).</summary>
    private static string[]? Strings(JsonElement el)
        => el.ValueKind == JsonValueKind.Array && el.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String)
            ? el.EnumerateArray().Select(e => e.GetString()!).ToArray()
            : null;

    private static string[] Launch(string command, IReadOnlyList<string> args)
    {
        var (program, argv) = AcpTerminalCommandLine.Launch(command, args, OperatingSystem.IsWindows());
        return [program, .. argv];
    }

    private static bool IsAllow(JsonElement request, string optionId)
    {
        if (!request.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array) return false;
        foreach (var option in options.EnumerateArray())
        {
            if (Str(option, "optionId") != optionId) continue;
            var kind = Str(option, "kind");
            return kind is "allow_once" or "allow_always"
                || (kind is null && optionId.StartsWith("allow", StringComparison.OrdinalIgnoreCase));
        }
        return false;
    }

    private static string? Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private sealed record Grant(string[] Launch, DateTime At);
}
