using System.Globalization;
using BeagleTerm.Acp;

namespace BeagleTerm.Utilities;

/// <summary>
/// E2E only: a browser test never starts a real agent CLI. A real one is signed in as the person who owns
/// the machine: it spends their quota, writes to their settings and can accept a question on their behalf.
/// One spec that queued a backlog task for <c>agy</c> did all three on a build machine, because a stand-in
/// first on PATH was not enough: the daemon adopts the login shell's PATH, which put the installed CLI
/// ahead of it (<see cref="UserShellEnvironment"/>).
///
/// <para>
/// So the rule is about the file, not about PATH order. In an E2E instance a guarded name resolves only to
/// a file in a stand-in directory (<see cref="AgentExecutableResolver"/>), a start of any other file with
/// that name is refused, and each refusal is written to a log the Playwright reporter reads, so the test
/// run fails and says why. A test that drives a real CLI on purpose names it in
/// <see cref="RealAgentsVariable"/>.
/// </para>
/// <para>
/// Not covered: an absolute path typed inside a running shell, and an agent started through another
/// program (<c>npx</c>, <c>node …/cli.js</c>). A bare name typed in a shell meets the refusing stubs in
/// <see cref="GuardVariable"/>'s directory. Off on the default instance, whatever the environment says.
/// </para>
/// </summary>
public sealed class AgentStandIns
{
    /// <summary>The directory of refusing stubs, one per guarded name. Set, it turns the guard on.</summary>
    public const string GuardVariable = "BEAGLE_E2E_AGENT_GUARD";

    /// <summary>The directory of stand-ins the run provides (tests/playwright/fixtures/agent-shims).</summary>
    public const string ShimsVariable = "BEAGLE_E2E_AGENT_SHIMS";

    /// <summary>More directories whose files may carry an agent's name: where the specs write their own fakes.</summary>
    public const string DirectoriesVariable = "BEAGLE_E2E_AGENT_STANDINS";

    /// <summary>Agents a run drives for real, by name, comma separated.</summary>
    public const string RealAgentsVariable = "BEAGLE_E2E_REAL_AGENTS";

    /// <summary>The file each refusal is appended to: time, agent, message, tab separated.</summary>
    public const string RefusalsVariable = "BEAGLE_E2E_AGENT_REFUSALS";

    /// <summary>The agent CLIs a test may not start.</summary>
    public static readonly IReadOnlyList<string> Guarded =
        ["claude", "agy", "codex", "codex-acp", "opencode", "copilot", "gemini"];

    /// <summary>Extensions a Windows install gives the same program.</summary>
    private static readonly string[] ProgramExtensions = [".exe", ".cmd", ".bat", ".com", ".ps1"];

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly Lazy<AgentStandIns> FromProcess = new(() =>
        From(Environment.GetEnvironmentVariable, BeagleTermPaths.IsDefaultInstance));

    /// <summary>The guard that is off: every name resolves and starts as it always did.</summary>
    public static readonly AgentStandIns Off = new(null, null, [], [], null);

    private readonly string? _stubs;
    private readonly string? _shims;
    private readonly string[] _allowed;
    private readonly HashSet<string> _real;
    private readonly string? _refusals;

    private AgentStandIns(string? stubs, string? shims, IEnumerable<string> allowed, IEnumerable<string> real, string? refusals)
    {
        _stubs = stubs;
        _shims = shims;
        _allowed = [.. allowed.Select(Normalize).OfType<string>()];
        _real = new HashSet<string>(real, StringComparer.OrdinalIgnoreCase);
        _refusals = refusals;
    }

    /// <summary>This process's guard, decided once from its environment and instance.</summary>
    public static AgentStandIns Current => FromProcess.Value;

    public bool Enabled => _stubs is not null;

    /// <summary>The guard an environment asks for. Always <see cref="Off"/> on the default instance.</summary>
    public static AgentStandIns From(Func<string, string?> read, bool isDefaultInstance)
    {
        if (isDefaultInstance || read(GuardVariable) is not { Length: > 0 } stubs) return Off;
        var shims = read(ShimsVariable) is { Length: > 0 } s ? s : null;
        return new AgentStandIns(stubs, shims,
            [.. shims is null ? Array.Empty<string>() : [shims], .. AgentExecutableResolver.SplitPath(read(DirectoriesVariable))],
            (read(RealAgentsVariable) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            read(RefusalsVariable) is { Length: > 0 } log ? log : null);
    }

    /// <summary>
    /// The guarded agent <paramref name="command"/> names (a bare name or a path, with or without a
    /// program extension), or null: not an agent, opted in by name, or the guard is off.
    /// </summary>
    public string? AgentIn(string? command)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(command)) return null;
        var file = command[(command.LastIndexOfAny(['/', '\\']) + 1)..];
        var extension = ProgramExtensions.FirstOrDefault(e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        if (extension is not null) file = file[..^extension.Length];
        return Guarded.FirstOrDefault(g => string.Equals(g, file, StringComparison.OrdinalIgnoreCase)) is { } agent
            && !_real.Contains(agent) ? agent : null;
    }

    /// <summary>
    /// Whether a search may answer with this file. A stub never is an answer, not even for an agent the
    /// run opted in to: the search goes on to the real one.
    /// </summary>
    public bool MayResolveTo(string path)
    {
        if (!Enabled) return true;
        if (Normalize(_stubs!) is { } stubs && IsInside(path, stubs)) return false;
        return AgentIn(path) is null || IsStandIn(path);
    }

    /// <summary>
    /// Why <paramref name="executable"/> may not start, or null when it may. A guarded name still bare
    /// after the search has no stand-in. The refusal is logged for the reporter: call this where a
    /// program is about to start, never to find out whether an agent is installed.
    /// </summary>
    public string? Refuse(string executable)
    {
        if (AgentIn(executable) is not { } agent || IsStandIn(executable)) return null;
        var message = MessageFor(agent);
        Record(agent, message);
        return message;
    }

    /// <summary>Fixed text around a name from <see cref="Guarded"/>, so it is safe to send to a client.</summary>
    public static string MessageFor(string agent) =>
        $"E2E: '{agent}' has no stand-in here, and a browser test never starts a real agent CLI. Add one to " +
        $"tests/playwright/fixtures/agent-shims, or opt in by name with {RealAgentsVariable}={agent}.";

    /// <summary>
    /// A PATH with the stand-ins and then the refusing stubs first, so a bare name typed in a shell meets
    /// them before any installed CLI.
    /// </summary>
    public string? LeadPath(string? path)
    {
        if (!Enabled) return path;
        string[] lead = [.. new[] { _shims, _stubs }.OfType<string>()];
        return string.Join(Path.PathSeparator,
            lead.Concat(AgentExecutableResolver.SplitPath(path).Where(p => !lead.Contains(p, StringComparer.Ordinal))));
    }

    /// <summary>Puts this process's PATH in <see cref="LeadPath"/>'s order. Nothing to do when the guard is off.</summary>
    public void ApplyToProcessPath()
    {
        if (Enabled) Environment.SetEnvironmentVariable("PATH", LeadPath(Environment.GetEnvironmentVariable("PATH")));
    }

    /// <summary>One line for the daemon's log.</summary>
    public string Describe() =>
        $"{GuardVariable}: agent CLIs start only from {string.Join(", ", _allowed)}" +
        (_real.Count == 0 ? "" : $"; real ones allowed by name: {string.Join(", ", _real)}");

    private bool IsStandIn(string path) =>
        path.IndexOfAny(['/', '\\']) >= 0 && _allowed.Any(dir => IsInside(path, dir));

    private static bool IsInside(string path, string directory) =>
        Normalize(path) is { } full && full.StartsWith(directory + Path.DirectorySeparatorChar, PathComparison);

    private static string? Normalize(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception) { return null; } // a malformed entry allows nothing
    }

    private void Record(string agent, string message)
    {
        if (_refusals is null) return;
        try
        {
            if (Path.GetDirectoryName(_refusals) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            File.AppendAllText(_refusals, string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:O}\t{agent}\t{message}\n"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The start is refused either way; only the reporter's line is lost.
        }
    }
}
