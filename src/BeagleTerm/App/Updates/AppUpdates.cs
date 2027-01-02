namespace BeagleTerm.App.Updates;

/// <summary>
/// The one <see cref="UpdateService"/> of the process. App-wide rather than per router: a page
/// reload builds a new router, and must not restart the schedule or lose a downloaded update.
/// <para>
/// A development build (<see cref="BeagleTerm.Utilities.BuildInfo.IsDevelopment"/>) has it disabled: it follows main, and a
/// public release would take it back.
/// Environment: <c>BEAGLE_UPDATE=off</c> disables it; <c>BEAGLE_UPDATE_CHANNEL</c> picks a channel
/// (e.g. <c>beta-win</c>, the channel a <c>vX.Y.Z-beta.N</c> tag publishes to); <c>BEAGLE_UPDATE_URL</c> overrides the feed base (https only, still signed). On Linux and macOS
/// (no Velopack package) <see cref="ReleaseListUpdateEngine"/> only reports a newer release; <c>BEAGLE_UPDATE_API_URL</c>
/// overrides the releases list it reads.
/// </para>
/// </summary>
internal static class AppUpdates
{
    private static readonly Lazy<UpdateService> _service = new(Create);

    public static UpdateService Service => _service.Value;

    private static readonly Lazy<UpdateNotice> _notice = new(() =>
        new UpdateNotice(BeagleTerm.Utilities.BeagleTermPaths.UpdateNoticeDirectory, log: m => DiagnosticLog.Log($"[UpdateNotice] {m}")));

    /// <summary>A deploy push's warning. Separate from <see cref="Service"/>, which is off in the development builds a push installs.</summary>
    public static UpdateNotice Notice => _notice.Value;

    /// <param name="setting"><c>BEAGLE_UPDATE</c>.</param>
    internal static bool Allowed(BeagleTerm.Utilities.BuildInfo build, string? setting) =>
        !build.IsDevelopment && !string.Equals(setting, "off", StringComparison.OrdinalIgnoreCase);

    private static UpdateService Create()
    {
        var enabled = Allowed(BeagleTerm.Utilities.BuildInfo.Of(typeof(AppUpdates).Assembly), Environment.GetEnvironmentVariable("BEAGLE_UPDATE"));
        var feed = Environment.GetEnvironmentVariable("BEAGLE_UPDATE_URL");
        if (string.IsNullOrWhiteSpace(feed)) feed = null;   // the releases repository (VelopackUpdateEngine.CreateSource)
        else if (!feed.EndsWith('/')) feed += "/";
        var channel = Environment.GetEnvironmentVariable("BEAGLE_UPDATE_CHANNEL");

        // The web host add-on runs out of the install directory too. The updater would end it and nothing would
        // start it again; it is stopped through its own stop and started again by the relaunched app — once that
        // app's local session server is up (WebHostRestart, from MessageRouter), never at service creation, where it
        // raced the window for the daemon.
        var webHost = RemoteAccess.WebHostControl.ForThisInstance();
        var webResume = RemoteAccess.WebHostResume.PathFor(BeagleTerm.Utilities.PathSettings.Current);
        var attempt = UpdateAttempt.PathFor(BeagleTerm.Utilities.PathSettings.Current);
        void Log(string m) => DiagnosticLog.Log($"[AppUpdates] {m}");

        // Windows installs are Velopack packages and update themselves. The Linux and macOS archives are not: their
        // engine only reports a newer release and the installer command that upgrades in place.
        IUpdateEngine engine = OperatingSystem.IsWindows()
            ? new VelopackUpdateEngine(feed, string.IsNullOrWhiteSpace(channel) ? null : channel)
            : ReleaseListUpdateEngine.ForThisProcess();
        var service = new UpdateService(
            engine,
            () => InstallHolders.LocalServerHolds(AppContext.BaseDirectory, Log),
            (version, endSessions) =>
            {
                UpdateAttempt.Record(attempt, version, Log);
                RemoteAccess.WebHostResume.RecordAndStop(webHost, webResume, TimeSpan.FromSeconds(10), Log);
                if (endSessions) AppControl.StopLocalDaemon("applying an update");
            },
            enabled: enabled,
            notInstalled: UpdateAttempt.Take(attempt, engine.CurrentVersion, Log));
        service.Start();
        return service;
    }
}
