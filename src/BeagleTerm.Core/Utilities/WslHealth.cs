using System.ComponentModel;
using System.Text.RegularExpressions;

namespace BeagleTerm.Utilities;

/// <summary>What WSL on this computer can do right now, as one word.</summary>
public enum WslHealthState
{
    /// <summary><c>wsl.exe</c> answered and listed its distributions (possibly none).</summary>
    Available,
    /// <summary>WSL is not installed or not enabled, or <c>wsl.exe</c> is not there at all.</summary>
    NotInstalled,
    /// <summary><c>wsl.exe</c> did not answer within its budget: the WSL service is hung.</summary>
    NotResponding,
    /// <summary><c>wsl.exe</c> answered with a WSL error code (<see cref="WslHealthReport.ErrorCode"/>).</summary>
    ServiceError,
    /// <summary>WSL works, but not the distribution that was asked for (<see cref="WslHealth.CheckDistroAsync"/>).</summary>
    DistroMissing,
    /// <summary>WSL works and has no distribution installed; a connect to the default one cannot work.</summary>
    NoDistros,
}

/// <summary>
/// One answer from <see cref="WslHealth"/>. <see cref="UserMessage"/> is composed here from the state, a code that
/// passed <see cref="WslHealth.SafeCode"/>, the budget and a distro name the client itself asked for — nothing
/// <c>wsl.exe</c> printed reaches it — so it is safe to send to a client verbatim.
/// </summary>
public sealed record WslHealthReport(
    WslHealthState State,
    IReadOnlyList<string> Distros,
    TimeSpan Elapsed,
    TimeSpan Budget,
    DateTimeOffset At,
    string? ErrorCode = null,
    string? Distro = null,
    string? Detail = null)
{
    public bool IsUsable => State == WslHealthState.Available;

    /// <summary>The state as the wire spells it (<c>available</c>, <c>not-responding</c>, …).</summary>
    public string Wire => WslHealth.WireName(State);

    /// <summary>A sentence for the user: what is wrong with WSL and what to do about it. Null when nothing is.</summary>
    public string? UserMessage => State switch
    {
        WslHealthState.Available => null,
        WslHealthState.NotResponding =>
            $"WSL isn't responding — wsl.exe didn't answer in {Seconds(Budget)}s. Windows' WSL service may be hung; " +
            "restart it (Restart-Service LxssManager, or WslService on newer Windows, in an admin PowerShell), or reboot.",
        WslHealthState.NotInstalled =>
            "WSL is not installed — install it with 'wsl --install' in an admin PowerShell, then restart Windows.",
        WslHealthState.ServiceError => ErrorCode is { } code
            ? $"WSL service error {code} — {WslHealth.DescribeCode(code)}"
            : "WSL reported an error — run 'wsl --status' in a terminal to see it; restarting the WSL service " +
              "(Restart-Service LxssManager) or rebooting usually clears it.",
        WslHealthState.DistroMissing =>
            $"Distro '{WslHealth.SafeDistro(Distro)}' not found — it is not in 'wsl --list'. Check the name, or install " +
            "it with 'wsl --install -d <name>'.",
        WslHealthState.NoDistros =>
            "WSL has no Linux distribution installed — install one with 'wsl --install -d Ubuntu'.",
        _ => "WSL is unavailable.",
    };

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// The one owner of "can WSL be used right now" (AGENTS.md: a transport decision has one owner). Every caller that
/// would otherwise run its own <c>wsl.exe</c> check — a connect, the connection picker, the profile editor's distro
/// list, the doctor, an attach-only probe — asks here.
///
/// <para>
/// <b>Why it exists.</b> When the WSL service hangs, every <c>wsl.exe</c> invocation hangs with it, including
/// <c>wsl --shutdown</c>. Each caller used to find that out for itself, on its own budget: the picker waited 10s
/// before it showed any SSH host, a connect sat 60s in its cold-boot stage and then said "timed out", and a
/// reconnect loop spawned a fresh hung <c>wsl.exe</c> per attempt. The probe here is bounded
/// (<see cref="ProbeTimeout"/>), killed with its process tree when it runs out, shared by everyone asking at once
/// (single flight), and its answer is cached briefly — longer for a working WSL than for a broken one, so a repair
/// is noticed quickly and a hung service is asked at most once per <see cref="BadFor"/>.
/// </para>
/// <para>
/// <b>What a user sees or acts on is fresh.</b> The connection picker and a connect's own check
/// (<see cref="GetFreshAsync"/>, <see cref="CheckDistroAsync"/> with <c>fresh</c>) accept a WORKING answer only while
/// it is <see cref="FreshFor"/> old; background callers keep <see cref="GoodFor"/>. A service that hung seconds after
/// a good probe used to be listed as available for the rest of the 30s, and a connect went on into it until its
/// 10s-quiet watchdog noticed. A broken answer keeps <see cref="BadFor"/> for everyone, so freshness never adds a
/// probe of a hung service — and a healthy probe answers in well under a second.
/// </para>
/// <para>
/// The probe is <c>wsl --list --quiet</c>: it needs the WSL service and nothing else — it starts no VM and boots no
/// distro — so its answer is about WSL itself, and its output is the distribution list the callers wanted anyway.
/// </para>
/// </summary>
public static class WslHealth
{
    /// <summary>How long the probe may take. A healthy <c>wsl --list</c> answers in well under a second.</summary>
    public static TimeSpan ProbeTimeout { get; internal set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a working WSL is believed without asking again.</summary>
    public static TimeSpan GoodFor { get; internal set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a broken WSL is believed. Short: a restarted service should be noticed by the next retry.</summary>
    public static TimeSpan BadFor { get; internal set; } = TimeSpan.FromSeconds(10);

    /// <summary>How old a working answer may be when a user is shown it or acts on it (<see cref="GetFreshAsync"/>).</summary>
    public static TimeSpan FreshFor { get; internal set; } = TimeSpan.FromSeconds(3);

    /// <summary>Runs <c>wsl.exe</c>; tests substitute a fake that hangs, fails or is missing.</summary>
    internal static Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<WslCli.Captured>> Runner { get; set; }
        = (args, timeout, ct) => WslCli.RunCapturedAsync(args, timeout, ct);

    /// <summary>The clock the cache ages on.</summary>
    internal static TimeProvider Clock { get; set; } = TimeProvider.System;

    private static readonly object Gate = new();
    private static WslHealthReport? _last;
    private static Task<WslHealthReport>? _inFlight;
    private static long _probes;

    /// <summary>Probes run since start (tests: proves callers shared one).</summary>
    internal static long ProbeCount => Interlocked.Read(ref _probes);

    /// <summary>The last answer, without asking. Null before the first probe.</summary>
    public static WslHealthReport? Last { get { lock (Gate) return _last; } }

    /// <summary>Raised after every probe, with its answer (diagnostics; a state change is the caller's to notice).</summary>
    public static event Action<WslHealthReport>? Probed;

    /// <summary>Forgets the cached answer; the next <see cref="GetAsync"/> probes.</summary>
    public static void Invalidate() { lock (Gate) _last = null; }

    /// <summary>Test reset: forgets everything and restores the defaults.</summary>
    internal static void ResetForTests()
    {
        lock (Gate) { _last = null; _inFlight = null; }
        Runner = (args, timeout, ct) => WslCli.RunCapturedAsync(args, timeout, ct);
        Clock = TimeProvider.System;
        ProbeTimeout = TimeSpan.FromSeconds(10);
        GoodFor = TimeSpan.FromSeconds(30);
        BadFor = TimeSpan.FromSeconds(10);
        FreshFor = TimeSpan.FromSeconds(3);
    }

    /// <summary>
    /// WSL's health for something a user sees or acts on: like <see cref="GetAsync"/>, but a working answer older than
    /// <see cref="FreshFor"/> is asked again. A broken answer is kept for <see cref="BadFor"/> as everywhere.
    /// </summary>
    public static Task<WslHealthReport> GetFreshAsync(CancellationToken ct = default) => GetCoreAsync(false, FreshFor, ct);

    /// <summary>
    /// WSL's health: the cached answer while it is fresh, else one probe shared by every caller waiting for it.
    /// <paramref name="force"/> skips the cache (a user's Retry, a connect that has gone quiet). The caller's
    /// <paramref name="ct"/> ends only its own wait, never the shared probe.
    /// </summary>
    public static Task<WslHealthReport> GetAsync(bool force = false, CancellationToken ct = default)
        => GetCoreAsync(force, GoodFor, ct);

    private static Task<WslHealthReport> GetCoreAsync(bool force, TimeSpan goodFor, CancellationToken ct)
    {
        Task<WslHealthReport> probe;
        lock (Gate)
        {
            if (!force && _last is { } last && Clock.GetUtcNow() - last.At < (last.IsUsable ? goodFor : BadFor))
                return Task.FromResult(last);
            probe = _inFlight ??= Task.Run(ProbeAndPublishAsync);
        }
        return probe.WaitAsync(ct);
    }

    /// <summary>
    /// WSL's health for one distribution (null: the default one). A working WSL without that distribution is
    /// <see cref="WslHealthState.DistroMissing"/>; one with none at all is <see cref="WslHealthState.NoDistros"/>.
    /// <paramref name="fresh"/>: a connect about to use WSL, which takes a working answer only while it is fresh.
    /// </summary>
    public static async Task<WslHealthReport> CheckDistroAsync(string? distro, bool force = false, CancellationToken ct = default,
        bool fresh = false)
    {
        var report = await GetCoreAsync(force, fresh ? FreshFor : GoodFor, ct).ConfigureAwait(false);
        if (!report.IsUsable) return report with { Distro = distro };
        if (report.Distros.Count == 0)
            return report with { State = WslHealthState.NoDistros, Distro = distro };
        if (distro is not null && !report.Distros.Contains(distro, StringComparer.OrdinalIgnoreCase))
            return report with { State = WslHealthState.DistroMissing, Distro = distro };
        return report with { Distro = distro };
    }

    private static async Task<WslHealthReport> ProbeAndPublishAsync()
    {
        WslHealthReport report;
        try
        {
            report = await ProbeAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (Gate) _inFlight = null;
        }
        lock (Gate) _last = report;
        try { Probed?.Invoke(report); } catch { /* a diagnostics subscriber never breaks the probe */ }
        return report;
    }

    private static async Task<WslHealthReport> ProbeAsync()
    {
        Interlocked.Increment(ref _probes);
        var budget = ProbeTimeout;
        var started = Clock.GetTimestamp();
        WslCli.Captured run;
        try
        {
            run = await Runner(["--list", "--quiet"], budget, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new WslHealthReport(WslHealthState.NotResponding, [], Clock.GetElapsedTime(started), budget, Clock.GetUtcNow(),
                Detail: $"wsl --list --quiet did not answer within {budget.TotalSeconds:0.#}s (killed)");
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return new WslHealthReport(WslHealthState.NotInstalled, [], Clock.GetElapsedTime(started), budget, Clock.GetUtcNow(),
                Detail: $"wsl.exe could not be started: {ex.Message}");
        }
        return FromRun(run, Clock.GetElapsedTime(started), budget, Clock.GetUtcNow());
    }

    /// <summary>Reads one finished <c>wsl --list --quiet</c> run.</summary>
    internal static WslHealthReport FromRun(WslCli.Captured run, TimeSpan elapsed, TimeSpan budget, DateTimeOffset at)
    {
        var text = (run.Stderr + "\n" + run.Stdout).Trim();
        if (run.ExitCode == 0)
            return new WslHealthReport(WslHealthState.Available, WslCli.SplitNames(run.Stdout), elapsed, budget, at);

        // "no installed distributions" exits non-zero but is a working WSL: it answered.
        if (SaysNoDistributions(text))
            return new WslHealthReport(WslHealthState.Available, [], elapsed, budget, at, Detail: Trim(text));

        var (state, code) = Classify(text) ?? (WslHealthState.ServiceError, ExtractCode(text));
        return new WslHealthReport(state, [], elapsed, budget, at, ErrorCode: code,
            Detail: $"wsl --list --quiet exited {run.ExitCode}: {Trim(text)}");
    }

    private static string Trim(string s) => s.Length <= 2000 ? s : s[..2000] + "…";

    private static readonly Regex ErrorCodePattern = new(
        @"(?:Error code|Code d'erreur|Fehlercode|Código de error)\s*:\s*(?<code>[A-Za-z0-9_/]{1,80})",
        RegexOptions.CultureInvariant);

    private static readonly Regex HexCodePattern = new(@"\b0x[0-9A-Fa-f]{8}\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// What a piece of <c>wsl.exe</c>'s own output says about WSL, or null when it says nothing recognisable (the
    /// failure is then the command's, inside the distro). Used for the probe and for every connect-time call, so a
    /// connect that ran into a broken WSL reports the same thing the probe would have.
    /// </summary>
    public static (WslHealthState State, string? Code)? Classify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var code = ExtractCode(text);

        if (text.Contains("no distribution with the supplied name", StringComparison.OrdinalIgnoreCase)
            || text.Contains("DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase))
            return (WslHealthState.DistroMissing, code);
        if (SaysNoDistributions(text))
            return (WslHealthState.NoDistros, code);
        if (text.Contains("has not been enabled", StringComparison.OrdinalIgnoreCase)
            || text.Contains("is not installed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Virtual Machine Platform", StringComparison.OrdinalIgnoreCase)
            || text.Contains("optional component", StringComparison.OrdinalIgnoreCase)
            || code is not null && code.Contains("0x8007019e", StringComparison.OrdinalIgnoreCase))
            return (WslHealthState.NotInstalled, code);
        // Only wsl.exe's own "Error code: …" line makes it a service error: a command inside the distro may well
        // print a hex number, and that is its failure, not WSL's.
        if (code is not null && ErrorCodePattern.IsMatch(text))
            return (WslHealthState.ServiceError, code);
        return null;
    }

    private static bool SaysNoDistributions(string text)
        => text.Contains("has no installed distributions", StringComparison.OrdinalIgnoreCase)
           || text.Contains("WSL_E_DEFAULT_DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase);

    /// <summary>The WSL error code in <paramref name="text"/> (<c>Wsl/Service/0x8007274c</c>, <c>0x80070422</c>), if safe to show.</summary>
    internal static string? ExtractCode(string text)
    {
        var m = ErrorCodePattern.Match(text);
        if (m.Success && SafeCode(m.Groups["code"].Value) is { } named) return named;
        var hex = HexCodePattern.Match(text);
        return hex.Success ? hex.Value.ToLowerInvariant() : null;
    }

    /// <summary>A code is shown only when it is the shape WSL prints: letters, digits, <c>_</c> and <c>/</c>, short.</summary>
    public static string? SafeCode(string? code)
        => code is { Length: > 0 and <= 80 } && Regex.IsMatch(code, "^[A-Za-z0-9_/]+$") ? code : null;

    /// <summary>A distro name as it may appear in a message: printable, bounded.</summary>
    public static string SafeDistro(string? distro)
    {
        if (string.IsNullOrEmpty(distro)) return "(default)";
        var clean = new string(distro.Where(c => !char.IsControl(c)).Take(64).ToArray());
        return clean.Length == 0 ? "(default)" : clean;
    }

    /// <summary>What a code means and what to do: the codes users actually meet get their own sentence.</summary>
    public static string DescribeCode(string code)
    {
        var lower = code.ToLowerInvariant();
        if (lower.Contains("0x8007274c"))
            return "the WSL virtual machine did not answer in time. Run 'wsl --shutdown' (or restart the WSL service: " +
                   "Restart-Service LxssManager) and try again; if it keeps happening, reboot or run 'wsl --update'.";
        if (lower.Contains("0x80070422"))
            return "a Windows service WSL needs is disabled. Enable 'Virtual Machine Platform' / the LxssManager service, then retry.";
        if (lower.Contains("0x800701bc"))
            return "WSL needs a kernel update. Run 'wsl --update' in an admin PowerShell.";
        if (lower.Contains("0x80370102"))
            return "virtualization is turned off. Enable it in the firmware (BIOS/UEFI) settings and 'Virtual Machine Platform' in Windows.";
        if (lower.Contains("e_accessdenied") || lower.Contains("0x80070005"))
            return "access was denied. Run BeagleTerm as the user who installed the distribution.";
        return "the WSL service failed. Run 'wsl --status' to see more; restarting the WSL service " +
               "(Restart-Service LxssManager) or rebooting usually clears it.";
    }

    /// <summary>The wire spelling of a state.</summary>
    public static string WireName(WslHealthState state) => state switch
    {
        WslHealthState.Available => "available",
        WslHealthState.NotInstalled => "not-installed",
        WslHealthState.NotResponding => "not-responding",
        WslHealthState.ServiceError => "service-error",
        WslHealthState.DistroMissing => "distro-missing",
        WslHealthState.NoDistros => "no-distros",
        _ => "unknown",
    };
}
