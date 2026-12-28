using System.Reflection;
using BeagleTerm.Telemetry;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Telemetry;

/// <summary>
/// What the process environment says about usage statistics, read once. Kept as plain values so the
/// policy can be tested without touching the real environment.
/// </summary>
internal sealed record TelemetryEnvironment
{
    public const string SwitchVariable = "BEAGLE_TELEMETRY";
    public const string DoNotTrackVariable = "DO_NOT_TRACK";
    public const string UrlVariable = "BEAGLE_TELEMETRY_URL";
    /// <summary>Set by the E2E backend only: lets a spec reset the consent answer (never on the default instance).</summary>
    public const string E2eHookVariable = "BEAGLE_E2E_TELEMETRY_HOOK";

    public string? Switch { get; init; }
    public string? DoNotTrack { get; init; }
    public string? Url { get; init; }
    public bool IsCi { get; init; }
    public bool IsTestHost { get; init; }
    public bool IsDebugBuild { get; init; }
    public bool IsDefaultInstance { get; init; } = true;
    /// <summary>A release passes <c>-p:Version</c>; an unstamped build is 1.0.0.</summary>
    public bool VersionStamped { get; init; }
    public bool E2eHook { get; init; }
    /// <summary>Whether this product offers usage statistics at all (<see cref="UsageStatistics.Available"/>).</summary>
    public bool Available { get; init; } = UsageStatistics.Available;

    /// <summary>
    /// A packaged build (any Release build, stamped with a version or not) while the feature is not offered: nothing is asked, counted, stored or sent, the
    /// stored answer is not even read, and neither dry-run nor the E2E hook applies.
    /// </summary>
    public bool Withheld => !Available && !IsDebugBuild;

    private static readonly string[] CiVariables =
        ["CI", "GITHUB_ACTIONS", "TF_BUILD", "GITLAB_CI", "BUILDKITE", "JENKINS_URL", "TEAMCITY_VERSION", "CIRCLECI", "APPVEYOR"];

    public static TelemetryEnvironment FromProcess(string? informationalVersion)
    {
        static string? Env(string name) => Environment.GetEnvironmentVariable(name);
        var entry = Assembly.GetEntryAssembly()?.GetName().Name ?? "";
        var core = (informationalVersion ?? "").Split('+')[0];
        return new TelemetryEnvironment
        {
            Switch = Env(SwitchVariable),
            DoNotTrack = Env(DoNotTrackVariable),
            Url = Env(UrlVariable),
            IsCi = CiVariables.Any(v => !string.IsNullOrWhiteSpace(Env(v)) && !IsFalse(Env(v))),
            IsTestHost = entry.Contains("testhost", StringComparison.OrdinalIgnoreCase)
                || entry.Contains("xunit", StringComparison.OrdinalIgnoreCase)
                || AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "xunit.core" or "xunit.v3.core"),
#if DEBUG
            IsDebugBuild = true,
#endif
            IsDefaultInstance = BeagleTermPaths.IsDefaultInstance,
            VersionStamped = core is not ("" or "1.0.0" or "0.0.0" or "1.0.0.0"),
            E2eHook = Env(E2eHookVariable) == "1",
        };
    }

    internal static bool IsTrue(string? v) => v?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    internal static bool IsFalse(string? v) => v?.Trim().ToLowerInvariant() is "0" or "false" or "no" or "off";
}

/// <summary>Where a status came from, in the words the frontend shows.</summary>
internal enum TelemetryMode
{
    /// <summary>No answer: never asked, asked again after a major version, or closed (<see cref="TelemetryDecision.Closed"/>).</summary>
    Ask,
    /// <summary>The user said yes.</summary>
    On,
    /// <summary>The user said no.</summary>
    Off,
    /// <summary>The environment or the build forbids it; no card, no switch.</summary>
    Disabled,
}

/// <param name="Closed">The user closed the question without an answer. Still <see cref="TelemetryMode.Ask"/>, but it is not shown again, and nothing is counted.</param>
internal sealed record TelemetryDecision(TelemetryMode Mode, string? DisabledReason, bool DryRun, bool Closed = false)
{
    /// <summary>Counting in memory: only while asking (so the preview is real) or after a yes. Not once the question was closed.</summary>
    public bool Recording => !Closed && Mode is (TelemetryMode.Ask or TelemetryMode.On);
}

/// <summary>
/// The one rule for whether usage statistics may be collected and the user asked (docs/privacy/telemetry.md).
/// Pure: the environment, the stored answer and this build in, a decision out.
///
/// <list type="number">
///   <item>While the feature is not offered (<see cref="UsageStatistics.Available"/>), a packaged build is
///   disabled whatever the environment or a stored answer says.</item>
///   <item><c>BEAGLE_TELEMETRY=off</c> and <c>DO_NOT_TRACK=1</c> win over everything, a stored yes included.</item>
///   <item>A development build, a test host, CI, or any named instance never collects or asks — unless
///   <c>BEAGLE_TELEMETRY=dry-run</c>, which runs the whole consent flow and NEVER touches the network.</item>
///   <item>A yes stands until the user changes it.</item>
///   <item>A no is remembered and never asked again, except once after a later major version and only
///   if what is collected changed (the schema's fingerprint differs from the one the no was given to).</item>
///   <item>A question that was closed has no answer: nothing is counted, as after a no, and it is never asked again.
///   Settings still takes a yes or a no.</item>
///   <item>Otherwise: ask.</item>
/// </list>
/// </summary>
internal static class TelemetryPolicy
{
    /// <summary>The disabled reason of a build that does not offer usage statistics; the page then shows nothing of them.</summary>
    public const string Unavailable = "unavailable";

    public static TelemetryDecision Decide(TelemetryEnvironment env, TelemetryState state, int currentMajor, string fingerprint)
    {
        if (env.Withheld) return new(TelemetryMode.Disabled, Unavailable, false);

        var sw = env.Switch?.Trim().ToLowerInvariant();
        if (TelemetryEnvironment.IsFalse(sw)) return new(TelemetryMode.Disabled, "env", false);
        if (TelemetryEnvironment.IsTrue(env.DoNotTrack)) return new(TelemetryMode.Disabled, "dnt", false);

        var dryRun = sw == "dry-run";
        var release = !env.IsDebugBuild && env.VersionStamped && env.IsDefaultInstance && !env.IsCi && !env.IsTestHost;
        if (!release && !dryRun) return new(TelemetryMode.Disabled, "dev", false);

        switch (state.Decision)
        {
            case TelemetryState.Allowed:
                return new(TelemetryMode.On, null, dryRun);
            case TelemetryState.Declined:
                var reask = currentMajor > state.DecidedMajor
                    && !string.Equals(state.DecidedFingerprint, fingerprint, StringComparison.Ordinal);
                return new(reask ? TelemetryMode.Ask : TelemetryMode.Off, null, dryRun);
            case TelemetryState.Closed:
                return new(TelemetryMode.Ask, null, dryRun, Closed: true);
            default:
                return new(TelemetryMode.Ask, null, dryRun);
        }
    }

    /// <summary>
    /// The collector's base URL, or null when there is none to send to. <c>BEAGLE_TELEMETRY_URL</c>
    /// names one (https, or http to this machine for a local <c>wrangler dev</c>); otherwise the
    /// reserved default, which is used only once <see cref="DefaultCollectorLive"/> is set in a
    /// release — until the collector is deployed, sending is a no-op even with consent.
    /// </summary>
    public static Uri? CollectorBase(TelemetryEnvironment env)
    {
        if (!string.IsNullOrWhiteSpace(env.Url))
        {
            var raw = env.Url.Trim();
            foreach (var suffix in new[] { "/v1/batch", "/v1/batch/" })
                if (raw.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) raw = raw[..^suffix.Length];
            if (!Uri.TryCreate(raw.TrimEnd('/') + "/", UriKind.Absolute, out var u)) return null;
            if (!string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment)) return null;
            if (u.Scheme == Uri.UriSchemeHttps) return u;
            if (u.Scheme == Uri.UriSchemeHttp && (u.IsLoopback || u.Host is "localhost")) return u;
            return null;
        }
        return DefaultCollectorLive ? new Uri(DefaultCollector) : null;
    }

    /// <summary>The address reserved for the collector (services/telemetry-collector).</summary>
    public const string DefaultCollector = "https://telemetry.dev.standardbeagle.com/";

    /// <summary>
    /// False until the collector is deployed: flip it in the release that should start sending.
    /// While false nothing is ever sent to the default address, whatever the user answered.
    /// </summary>
    public static readonly bool DefaultCollectorLive = false;
}
