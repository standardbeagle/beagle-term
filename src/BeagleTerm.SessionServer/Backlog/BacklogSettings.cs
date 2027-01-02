using System.Globalization;
using BeagleTerm.SessionServer.Settings;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The backlog's settings on this host, from <c>backlog.kdl</c> beside <c>backlog.db</c>: <c>plans "on"</c>
/// (docs/design/backlog/READY.md) and <c>max-running "3"</c> (DESIGN.md §4), <c>free-waits "when-quiet"</c> (§5.2), <c>cpu-stop-at "40"</c> (§4.1). A file, and it wins over the variables, because a variable
/// does not hold: a live upgrade's daemon has the environment of the daemon before it, whatever the deploy sets, and one started by a
/// connect after a crash has none of it. A changed file counts at once (<see cref="SettingsFile{T}"/>).
/// </summary>
/// <param name="PlansFirst">Whether an item needs a plan before it starts.</param>
/// <param name="MaxRunning">The most agents at once, items and chat threads together. Null: room and accounts decide (<see cref="BacklogService.MaxRunning"/>).</param>
internal sealed record BacklogSettings(bool PlansFirst, int? MaxRunning)
{
    /// <summary>How long nobody has touched a branch before its work counts as left behind (<c>leftover-after "24"</c>, in hours).</summary>
    public TimeSpan LeftoverAfter { get; init; } = Branches.BranchRule.DefaultQuiet;

    /// <summary>
    /// Whether an agent's slot comes free on the first look that shows that it only waits (<c>free-waits "at-once"</c>, DESIGN.md §5.2), or
    /// only once this host was quiet for a while (<c>"when-quiet"</c>), as before 2026-12-28.
    /// </summary>
    public bool FreeWaitsAtOnce { get; init; } = true;
    internal const string FreeWaitsName = "free-waits";

    /// <summary>
    /// The CPU pressure over five minutes, in per cent, at which nothing starts by itself any more (<c>cpu-stop-at "40"</c>), and under which
    /// it goes on (<c>cpu-go-on-under "25"</c>). <c>cpu-stop-at "off"</c>, here null: the processor holds nothing back.
    /// </summary>
    public double? CpuStopAt { get; init; } = BacklogCpuLimits.Default.StopAt;
    public double CpuGoOnUnder { get; init; } = BacklogCpuLimits.Default.GoOnUnder;
    public BacklogCpuLimits? CpuLimits => CpuStopAt is { } stop ? new(stop, CpuGoOnUnder) : null;
    internal const string CpuStopAtName = "cpu-stop-at";
    internal const string CpuGoOnUnderName = "cpu-go-on-under";
    /// <summary>For a test's server, whose host is busy with other tests.</summary>
    internal const string CpuStopAtVariable = "BEAGLE_BACKLOG_CPU_STOP_AT";

    internal const string LeftoverAfterName = "leftover-after";
    internal const int MostLeftoverHours = 24 * 30;
    internal const string FileName = "backlog.kdl";
    internal const string PlansVariable = "BEAGLE_BACKLOG_PLANS";
    internal const string MaxRunningVariable = "BEAGLE_BACKLOG_MAX_RUNNING";
    internal const string MaxRunningName = "max-running";
    internal const int MostRunning = 64;

    /// <summary>
    /// What the file says; for what it leaves out the variable, then the default. A file that can't be understood at the start counts as
    /// plans on, and as the fewest agents: an item that waits is put right by mending the file, an agent that began is not.
    /// </summary>
    internal static SettingsFile<BacklogSettings> In(string directory, Func<string, string?> variable, Action<string> log)
    {
        int? max = int.TryParse(variable(MaxRunningVariable), out var n) && n > 0 ? Math.Min(n, MostRunning) : null;
        var without = new BacklogSettings(variable(PlansVariable) == "on", max);
        if (variable(CpuStopAtVariable) == "off") without = without with { CpuStopAt = null };
        return new(Path.Combine(directory, FileName), () => without, Set, log, s => s with { PlansFirst = true, FreeWaitsAtOnce = false, MaxRunning = s.MaxRunning ?? BacklogService.DefaultMaxRunning });
    }

    private static BacklogSettings Set(BacklogSettings settings, string name, string? value) => name switch
    {
        "plans" => settings with { PlansFirst = value switch { "on" => true, "off" => false, _ => throw new FormatException("plans is \"on\" or \"off\", in quotes") } },
        MaxRunningName => settings with
        {
            MaxRunning = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= MostRunning
                ? n : throw new FormatException($"{MaxRunningName} is a number from 1 to {MostRunning}, in quotes"),
        },
        LeftoverAfterName => settings with
        {
            LeftoverAfter = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var hours) && hours is > 0 and <= MostLeftoverHours
                ? TimeSpan.FromHours(hours) : throw new FormatException($"{LeftoverAfterName} is a number of hours from 1 to {MostLeftoverHours}, in quotes"),
        },
        FreeWaitsName => settings with
        {
            FreeWaitsAtOnce = value switch { "at-once" => true, "when-quiet" => false, _ => throw new FormatException($"{FreeWaitsName} is \"at-once\" or \"when-quiet\", in quotes") },
        },
        CpuStopAtName => settings with { CpuStopAt = value == "off" ? null : Percent(name, value, ", or \"off\"") },
        CpuGoOnUnderName => settings with { CpuGoOnUnder = Percent(name, value) },
        _ => settings,
    };

    private static double Percent(string name, string? value, string orElse = "") =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is > 0 and <= 100
            ? n : throw new FormatException($"{name} is a per cent from 1 to 100{orElse}, in quotes");
}
