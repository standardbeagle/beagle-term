using BeagleTerm.App.Crash;
using BeagleTerm.Telemetry;

namespace BeagleTerm.App.Telemetry;

/// <summary>
/// The process's one <see cref="TelemetryService"/>, like <see cref="Updates.AppUpdates"/>: app-wide,
/// because a page reload builds a new router and must not lose the day's counts or restart the loop.
/// Only the desktop window's router touches it (<see cref="MessageRouterOptions.Telemetry"/>): the web
/// host add-on is a second backend of the same instance and must not count or send a second time.
///
/// <para>
/// The static recording helpers are safe to call from anywhere and cost nothing until the service
/// exists and counting is allowed.
/// </para>
/// </summary>
internal static class AppTelemetry
{
    private static TelemetryService? _service;
    private static readonly object Gate = new();

    /// <summary>The service, created and started on first use.</summary>
    public static TelemetryService Service
    {
        get
        {
            if (Volatile.Read(ref _service) is { } s) return s;
            lock (Gate)
            {
                if (_service is not null) return _service;
                var version = CrashReport.AppVersion();
                var env = TelemetryEnvironment.FromProcess(version);
                var release = !env.IsDebugBuild && env.VersionStamped;
                var service = new TelemetryService(env, AppFacts.ForThisProcess(version, release, InstallKind()),
                    new TelemetryStore(), new HttpTelemetryTransport());
                try { service.Initialize(); }
                catch (Exception ex) { DiagnosticLog.Log($"[Telemetry] initialize failed ({ex.GetType().Name})"); }
                service.Start();
                Volatile.Write(ref _service, service);
                return service;
            }
        }
    }

    /// <summary>Whether the service exists (the window's router created it).</summary>
    public static bool IsCreated => Volatile.Read(ref _service) is not null;

    public static void Count(string feature) => Volatile.Read(ref _service)?.Count(feature);

    public static void Time(string metric, TimeSpan elapsed) => Volatile.Read(ref _service)?.Time(metric, elapsed);

    public static void Error(Exception ex) => Volatile.Read(ref _service)?.Error(ex);

    public static void RecordCrash(Exception ex) => Volatile.Read(ref _service)?.RecordCrash(ex);

    /// <summary>
    /// How this copy was installed, from its layout: a Velopack install keeps <c>Update.exe</c> one level
    /// above the app directory; a Linux or macOS system package lives under a system prefix.
    /// </summary>
    internal static string InstallKind()
    {
        try
        {
            var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (OperatingSystem.IsWindows())
            {
                var parent = Path.GetDirectoryName(dir);
                return parent is not null && File.Exists(Path.Combine(parent, "Update.exe")) ? "installer" : "portable";
            }
            return dir.StartsWith("/usr/", StringComparison.Ordinal) || dir.StartsWith("/opt/", StringComparison.Ordinal)
                || dir.StartsWith("/Applications/", StringComparison.Ordinal) ? "package" : "portable";
        }
        catch
        {
            return "source";
        }
    }
}
