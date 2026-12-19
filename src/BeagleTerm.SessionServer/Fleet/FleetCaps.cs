namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// What an over-use incident asks of <c>fleet-caps</c> (dev-setup's scanner, installed beside fleet-run on every
/// Linux machine): the tool settings in the run's project that size their workers by the host instead of the cores
/// the run booked — a jest <c>maxWorkers: '100%'</c>, Playwright's unset <c>workers</c>, an xunit <c>-1</c>. The
/// incident's note then names them with file:line instead of telling the agent to go and look. The scan runs on
/// the run's machine, in the run's own project root (tman's <c>projectRoot</c>, else its <c>cwd</c>), through
/// that machine's tman transport; it is cached there by the config files' hashes and recorded there with origin
/// <c>overuse</c>. No fleet-caps on the machine, a Windows machine, or any failure: no findings, and the note is
/// as before.
/// </summary>
internal static class FleetCaps
{
    /// <summary>How long the scan may take: one ssh hop plus a file walk (cached after the first).</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(TmanExec.ConnectTimeoutSeconds + 25);

    /// <summary>The most findings a note carries (the rest: run fleet-caps).</summary>
    internal const int MaxFindings = 6;

    /// <summary>
    /// <c>sh -s -- &lt;root&gt;</c>. Exits 0 whatever happens: no scanner, no directory or a scan that finds
    /// something (fleet-caps exits 1 then) are all answered by its output.
    /// </summary>
    internal const string Script = """
        caps="$HOME/.local/bin/fleet-caps"
        [ -x "$caps" ] || caps=$(command -v fleet-caps 2>/dev/null) || exit 0
        [ -d "$1" ] || exit 0
        "$caps" "$1" --cached --brief --record --origin overuse 2>/dev/null
        exit 0
        """;

    /// <summary>
    /// The findings in fleet-caps' <c>--brief</c> output (<c>file:line: tool setting value [severity]: why. Fix: ...</c>),
    /// the low ones left out (bounded by fleet-run's env already), each bounded, at most <see cref="MaxFindings"/>.
    /// </summary>
    internal static IReadOnlyList<string> Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return [];
        return output.Split('\n')
            .Select(l => new string(l.Trim().Where(c => !char.IsControl(c)).ToArray()))
            .Where(l => l.Length > 0 && l.Contains(": ", StringComparison.Ordinal) && !l.Contains(" [low]: ", StringComparison.Ordinal))
            .Select(l => l.Length > 400 ? l[..400] : l)
            .Take(MaxFindings + 1)
            .ToList();
    }

    /// <summary>The words for the agent's note: what fleet-caps found and the one command that fixes the mechanical ones.</summary>
    internal static string Sentence(IReadOnlyList<string> findings, string? root)
    {
        if (findings.Count == 0) return "";
        var shown = findings.Take(MaxFindings).Select((f, i) => $"({(char)('a' + i)}) {f}");
        var more = findings.Count > MaxFindings ? " (and more: run fleet-caps)" : "";
        return $"fleet-caps found what sizes its workers by the machine instead of the booking in {root ?? "the run's project"}: "
            + string.Join(" ", shown) + more + $" - fleet-caps {root ?? "<checkout>"} --fix applies the mechanical fixes. ";
    }
}
