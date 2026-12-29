using System.Globalization;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Settings;

/// <summary>
/// What the user may set for this host's session server, from <c>server.kdl</c> in its data folder, then the variables, then the defaults
/// (docs/design/live-settings.md lists the names). Whoever needs one asks <see cref="Current"/> when it needs it, so a changed file counts for
/// everything that begins afterwards.
/// </summary>
internal sealed partial record ServerSettings
{
    internal const string FileName = "server.kdl";
    /// <summary>How often the server looks at its settings files.</summary>
    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(2);

    /// <summary>Programs that may be connected to ask for something.</summary>
    public int MaxClients { get; init; } = ClientPlaces.DefaultMaxCalls;
    /// <summary>Lines kept behind a terminal's screen. A screen keeps the number it was made with.</summary>
    public int ScreenScrollback { get; init; } = 500;
    /// <summary>The deadline of a stop that names none.</summary>
    public TimeSpan ShutdownGrace { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a detached, idle shell of the user is kept; null: until it is shut down.</summary>
    public TimeSpan? DetachedShellRetention { get; init; }
    /// <summary>How often a backlog source is asked for new work.</summary>
    public TimeSpan BacklogSourcePoll { get; init; } = Backlog.BacklogSources.DefaultPullInterval;
    /// <summary>Free bytes below which continuous writes are skipped; 0: never.</summary>
    public long MinFreeDiskBytes { get; init; } = DiskSpaceGuard.DefaultFloorBytes;
    /// <summary>Whether a window that asks for compressed terminal output gets it (docs/design/typing-latency.md).</summary>
    public bool CompressOutput { get; init; } = true;
    public HostHealthThresholds Health { get; init; } = HostHealthThresholds.Default;

    private static SettingsFile<ServerSettings>? _file;

    /// <summary>What counts now. Without a file the variables, read each time.</summary>
    internal static ServerSettings Current => Volatile.Read(ref _file)?.Now ?? FromVariables(Environment.GetEnvironmentVariable);

    /// <summary>The file this process goes by from now on. Its server ends that with <see cref="Forget"/>.</summary>
    internal static SettingsFile<ServerSettings> Use(string directory, Action<string> log)
    {
        var file = new SettingsFile<ServerSettings>(Path.Combine(directory, FileName), () => FromVariables(Environment.GetEnvironmentVariable), Set, log);
        Volatile.Write(ref _file, file);
        return file;
    }

    internal static void Forget(SettingsFile<ServerSettings> file) => Interlocked.CompareExchange(ref _file, null, file);

    /// <param name="Variable">What it goes by when the file does not say.</param>
    private sealed record Setting(string Name, string Variable, Func<ServerSettings, string, ServerSettings> Set);

    /// <summary>The settings of a part of the server that keeps its own.</summary>
    private static partial Setting[] OfParts();

    private static readonly Setting[] All =
    [
        new("max-clients", "BEAGLE_MAX_CLIENTS", (s, v) => s with { MaxClients = Whole(v, 1) }),
        new("screen-scrollback", "BEAGLE_SCREEN_SCROLLBACK", (s, v) => s with { ScreenScrollback = Whole(v, 0) }),
        new("shutdown-grace-seconds", "BEAGLE_SHUTDOWN_GRACE_SECONDS",
            (s, v) => s with { ShutdownGrace = TimeSpan.FromSeconds(Math.Min(Whole(v, 0), Shutdown.ShutdownPlanner.MaxGrace.TotalSeconds)) }),
        new("detached-shell-retention-hours", global::BeagleTerm.SessionServer.DetachedShellRetention.EnvVar, (s, v) => s with { DetachedShellRetention = Retention(v) }),
        new("backlog-source-poll-seconds", "BEAGLE_BACKLOG_SOURCE_POLL_SECONDS",
            (s, v) => s with { BacklogSourcePoll = TimeSpan.FromSeconds(Math.Clamp(Whole(v, 1), 15, 3600)) }),
        new("min-free-disk-mb", DiskSpaceGuard.FloorEnvVar, (s, v) => s with { MinFreeDiskBytes = Whole(v, 0) * 1024L * 1024 }),
        new("compress-output", "BEAGLE_COMPRESS_OUTPUT", (s, v) => s with { CompressOutput = OnOff(v) }),
        new("host-psi-busy", "BEAGLE_HOST_PSI_BUSY", (s, v) => s with { Health = s.Health with { PsiBusy = Number(v) } }),
        new("disk-low-percent", "BEAGLE_DISK_LOW_PERCENT", (s, v) => s with { Health = s.Health with { DiskLowPercent = Number(v) } }),
        new("disk-low-gb", "BEAGLE_DISK_LOW_GB", (s, v) => s with { Health = s.Health with { DiskLowGb = Number(v) } }),
        new("disk-critical-percent", "BEAGLE_DISK_CRITICAL_PERCENT", (s, v) => s with { Health = s.Health with { DiskCriticalPercent = Number(v) } }),
        new("disk-critical-gb", "BEAGLE_DISK_CRITICAL_GB", (s, v) => s with { Health = s.Health with { DiskCriticalGb = Number(v) } }),
        new(PromptCacheWarnTokensName, "BEAGLE_PROMPT_CACHE_WARN_TOKENS", (s, v) => s with { PromptCacheWarnTokens = Whole(v, 1) }),
        .. OfParts(),
    ];

    /// <summary>The names of the file's settings, for the test that holds the documentation to them.</summary>
    internal static IEnumerable<string> Names => All.Select(a => a.Name);

    /// <summary>The defaults, moved by whichever variables are set to something usable.</summary>
    internal static ServerSettings FromVariables(Func<string, string?> variable)
    {
        var settings = new ServerSettings();
        foreach (var one in All)
        {
            if (variable(one.Variable) is not { } value || string.IsNullOrWhiteSpace(value)) continue;
            try { settings = one.Set(settings, value.Trim()); }
            catch (FormatException) { /* as if it were not set */ }
        }
        return settings;
    }

    private static ServerSettings Set(ServerSettings settings, string name, string? value)
    {
        foreach (var one in All)
        {
            if (one.Name != name) continue;
            try { return one.Set(settings, value ?? throw new FormatException("a value in quotes is missing")); }
            catch (FormatException ex) { throw new FormatException($"{name}: {ex.Message}"); }
        }
        return settings;
    }

    private static int Whole(string value, int least) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= least
            ? n : throw new FormatException($"it is a whole number from {least}");

    private static double Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n >= 0 && double.IsFinite(n)
            ? n : throw new FormatException("it is a number from 0");

    private static bool OnOff(string value) => value.ToLowerInvariant() switch
    {
        "on" => true,
        "off" => false,
        _ => throw new FormatException("it is \"on\" or \"off\""),
    };

    /// <summary>A mistake must never turn into a shorter time than the user asked for.</summary>
    private static TimeSpan? Retention(string value) =>
        value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null
        : Number(value) is > 0 and var hours ? TimeSpan.FromHours(Math.Min(hours, TimeSpan.MaxValue.TotalHours / 2)) : null;
}
