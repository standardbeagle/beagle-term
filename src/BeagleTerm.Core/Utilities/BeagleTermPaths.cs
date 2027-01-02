namespace BeagleTerm.Utilities;

/// <summary>
/// Where this instance keeps its state, and what namespace its daemon lives in.
///
/// <para>
/// Two copies of the app can share everything or share nothing, and which one you get is decided
/// here. By default they share: one database of desktops, one daemon, so a second window reconnects
/// to the work already running — that is the tmux model and it is what most people want. Naming an
/// instance (<c>--instance work</c> or <c>BEAGLETERM_INSTANCE</c>) gives that copy its own database
/// AND its own socket namespace, so it cannot see, reconnect to, or shut down the other's sessions.
/// </para>
///
/// <para>
/// <b>Both halves or neither.</b> Isolating the database alone would leave two instances sharing a
/// daemon, so one could still reach the other's PTY sessions through ids it happened to learn;
/// isolating the socket alone would leave them writing the same desktop rows from two daemons.
/// Instance identity is therefore a single value that scopes both, rather than two flags a caller
/// can set inconsistently.
/// </para>
/// </summary>
public static class BeagleTermPaths
{
    /// <summary>Environment variable naming this instance. Empty or unset means the shared default.</summary>
    public const string InstanceVariable = "BEAGLETERM_INSTANCE";

    /// <summary>The instance every copy joins unless told otherwise.</summary>
    public const string DefaultInstance = "default";

    /// <summary>
    /// This process's instance name, normalised. Never empty, never path-bearing: the name becomes
    /// a directory component and part of a socket path, so a caller passing <c>../../etc</c> would
    /// otherwise choose where the app writes.
    /// </summary>
    public static string InstanceName => Normalize(Environment.GetEnvironmentVariable(InstanceVariable));

    /// <summary>True when this process is sharing the default instance with any other copy.</summary>
    public static bool IsDefaultInstance =>
        string.Equals(InstanceName, DefaultInstance, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="instance"/> is one the browser tests run on: <c>e2e</c>, a lane beside it
    /// (<c>e2e-w1</c>, <c>e2e-w2</c>, ...) or CI's <c>ci</c>. A list of names and not a pattern anybody can fall into:
    /// what this allows ends every terminal of the instance, so <c>default</c>, <c>dev</c> and any name a user picks
    /// are never one.
    /// </summary>
    public static bool IsTestInstance(string? instance)
    {
        const string lane = "e2e-w";
        var name = Normalize(instance);
        return name is "e2e" or "ci"
            || (name.Length > lane.Length && name.StartsWith(lane, StringComparison.Ordinal)
                && name.AsSpan(lane.Length).IndexOfAnyExceptInRange('0', '9') < 0);
    }

    /// <summary>
    /// Reduces a caller-supplied instance name to something safe to put in a path. Anything outside
    /// <c>[A-Za-z0-9._-]</c> becomes a hyphen, the result is lower-cased and length-capped, and an
    /// empty result falls back to the default rather than producing a nameless directory.
    ///
    /// <para>
    /// The cap matters beyond tidiness: the instance name lands in a Unix socket path, and
    /// <c>sun_path</c> is a hard 108 bytes that fails <c>bind()</c> rather than truncating. See
    /// <see cref="SocketPathBuilder"/>.
    /// </para>
    /// </summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return DefaultInstance;

        var cleaned = new string(name.Trim()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-')
            .ToArray())
            .Trim('-', '.')
            .ToLowerInvariant();

        if (cleaned.Length == 0) return DefaultInstance;
        // Trim again after the cap: a cut that lands on a '-' or '.' left a name that normalizes to
        // something else, and the name is normalized again on the far side (the daemon reads
        // BEAGLETERM_INSTANCE, which RemoteHostLayout sets to this result), so the GUI and its
        // daemon named different socket directories.
        return cleaned.Length <= 24 ? cleaned : cleaned[..24].TrimEnd('-', '.');
    }

    /// <summary>The shared root: <c>~/.config/beagleterm</c>.</summary>
    public static string ConfigRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".config", "beagleterm");

    /// <summary>
    /// The user's key bindings, <c>keys.kdl</c> under <see cref="ConfigRoot"/>, else the file
    /// <c>BEAGLE_KEYS_FILE</c> names. The user's configuration, so every instance reads the same one.
    /// </summary>
    public static string KeysConfigPath
    {
        get
        {
            var named = Environment.GetEnvironmentVariable("BEAGLE_KEYS_FILE");
            return string.IsNullOrEmpty(named) ? Path.Combine(ConfigRoot, "keys.kdl") : named;
        }
    }

    /// <summary>
    /// This instance's data directory. The default instance keeps the historical location so an
    /// existing install is not silently orphaned from its own desktops by an upgrade; a named one
    /// gets <c>instances/&lt;name&gt;</c>. The root moves with the <c>data</c> setting
    /// (<see cref="PathSettings"/>).
    /// </summary>
    public static string DataDirectory => DataDirectoryFor(InstanceName);

    public static string DataDirectoryFor(string? instance) => DataDirectoryFor(instance, PathSettings.Current);

    /// <summary>
    /// This instance's secrets vault (<c>docs/design/secrets/SPEC.md</c> §4.2): under the data
    /// directory, so it is per instance exactly as the database is — an E2E or dev instance never
    /// opens the installed app's vault. Only the LOCAL daemon ever uses it; a remote daemon keeps
    /// leases in memory and writes nothing here.
    /// </summary>
    public static string SecretsDirectory => Path.Combine(DataDirectory, "secrets");

    /// <summary>
    /// The copies of the <c>tbl</c> PowerShell module this instance's terminals load (docs/features/tbl.md), and which notices
    /// about it were given. Per instance: each sweeps the copies of its own older builds.
    /// </summary>
    public static string PromptTableDirectory => Path.Combine(ProgramCopiesDirectoryFor(InstanceName, PathSettings.Current), PromptTableFolderName);

    /// <summary>Module packages on their way from the gallery to a host. Not the temp folder: that can be memory.</summary>
    public static string ModuleDownloadsDirectory => Path.Combine(DataDirectory, "module-downloads");

    /// <summary>The key by which this computer's phone service is known to the user's hosts (<see cref="Messaging.CourierProof"/>).</summary>
    public static string CourierKeyPath => Path.Combine(DataDirectory, "courier-key");

    /// <summary>
    /// The fleet's resources (<c>bctl fleet resources</c>): the machines agents take turns on. Read
    /// and written only by the LOCAL daemon, which owns the lease table; per instance, like the vault,
    /// so an E2E or dev instance never books the installed app's machines.
    /// </summary>
    public static string FleetResourcesPath => Path.Combine(DataDirectory, "fleet-resources.json");

    /// <summary>
    /// The HTTP client's saved collections and environments, on the host whose daemon keeps them:
    /// a WSL or SSH session's requests are that host's files. Per instance, under the data directory.
    /// Never holds a secret's value — environments store <c>{{secret:NAME}}</c> references.
    /// </summary>
    public static string HttpClientDirectory => Path.Combine(DataDirectory, "http-client");

    /// <summary>
    /// The record of finished build/test/lint runs (docs/features/checks.md), kept by each daemon for
    /// its own host so a restart still knows how the last build went. Bounded; per instance.
    /// </summary>
    public static string ChecksPath => Path.Combine(DataDirectory, "checks.json");

    /// <summary>
    /// The leftover-process setting (off / report / auto) the user chose for this instance's daemon on this host
    /// (<c>leftover.mode</c>). One small file; absent means the default.
    /// </summary>
    public static string LeftoverSettingsPath => Path.Combine(DataDirectory, "leftovers.json");

    /// <summary>Whose the worktrees, branches, terminals and temporary folders are that this instance made here, and what ends them (docs/features/lifetimes.md).</summary>
    public static string LifetimesDirectory => Path.Combine(DataDirectory, LifetimesFolderName);

    public const string LifetimesFolderName = "lifetimes";

    /// <summary>The jobs of this instance here, each with what is kept of its output (docs/features/job-endings.md).</summary>
    public const string JobsFolderName = "jobs";

    /// <summary>
    /// Whether this instance's daemon stops containers nobody uses, and how many in one pass (<c>container.setting</c>). Which
    /// containers it may stop is in <c>containers.kdl</c> beside it, which the user writes.
    /// </summary>
    public static string ContainerStopSettingsPath => Path.Combine(DataDirectory, "container-stop.json");

    /// <summary>What it stopped, written before each stop: the way back (docs/features/container-idle-stop.md).</summary>
    public static string ContainerStopsPath => Path.Combine(DataDirectory, "container-stops.json");

    /// <summary>
    /// Whether this host's old transcripts and temporary folders are cleaned up, and how many in one pass (<c>cleanup.setting</c>). Which
    /// folders, and after how long, is in <c>cleanup.kdl</c> beside it, which the user writes (docs/features/disk-cleanup.md).
    /// </summary>
    public static string DiskCleanupSettingsPath => Path.Combine(DataDirectory, "disk-cleanup.json");

    /// <summary>
    /// Whether worktrees and branches go once their work is merged, how many in one run, and which ignored files keep a folder
    /// (<c>mergedCleanup.setting</c>, docs/features/merged-cleanup.md).
    /// </summary>
    public static string MergedCleanupSettingsPath => Path.Combine(DataDirectory, "merged-cleanup.json");

    /// <summary>What was cleaned up, written before it is done.</summary>
    public static string DiskCleanupRecordsPath => Path.Combine(DataDirectory, "cleanups.json");

    /// <summary>The compressed originals of trimmed transcripts, for as long as they can be put back.</summary>
    public static string DiskCleanupOriginalsDirectory => Path.Combine(DataDirectory, "cleanup-originals");

    /// <summary>
    /// The smart <c>cd</c>'s own frecency record (docs/features/smart-cd.md): the directories this host's terminals and
    /// consoles visited, ranked as zoxide ranks them, used when the host has no <c>zoxide</c>. Bounded; per instance.
    /// </summary>
    public static string SmartCdPath => Path.Combine(DataDirectory, "smart-cd.json");

    /// <summary>
    /// Usage statistics (docs/privacy/telemetry.md): the consent answer, the random install id, the
    /// bounded queue of finished days and the local log of everything sent. Written only by the GUI
    /// backend of the desktop window, the one process that sends. Per instance, so a dev or E2E
    /// instance never reads or changes the installed app's answer.
    /// </summary>
    public static string TelemetryDirectory => Path.Combine(DataDirectory, "telemetry");

    /// <summary>
    /// What a deploy pipeline says is coming to this computer (docs/features/build-status.md): the changes merged but
    /// not yet deployed, and why each waits. Written by the pipeline (<c>scripts/deploy-status.sh</c>), only read here,
    /// by the local daemon. Opt-in: absent, the window shows its build and its own update state and nothing else.
    /// It describes the installed app, so the shared one is <c>~/.config/beagleterm/deploy-status.json</c>, read by
    /// every instance; a named instance's own file in its data directory wins over it (a dev or E2E instance can be
    /// told about its own build without touching the installed app's). <c>BEAGLE_DEPLOY_STATUS_FILE</c> overrides both.
    /// </summary>
    public static string DeployStatusPath
    {
        get
        {
            if (Environment.GetEnvironmentVariable("BEAGLE_DEPLOY_STATUS_FILE") is { Length: > 0 } file) return file;
            var own = Path.Combine(DataDirectory, DeployStatusFileName);
            return File.Exists(own) ? own : Path.Combine(ConfigRoot, DeployStatusFileName);
        }
    }

    /// <summary>
    /// Where a deploy push and this instance's window exchange the update notice and its answer. Under <see cref="ConfigRoot"/>
    /// whatever the <c>data</c> setting says: scripts/push-windows-apply.ps1 names the same folder and does not read the settings.
    /// </summary>
    public static string UpdateNoticeDirectory => InstanceDirectory(ConfigRoot, InstanceName);

    /// <summary>The deploy status file's name (<see cref="DeployStatusPath"/>).</summary>
    public const string DeployStatusFileName = "deploy-status.json";

    /// <summary>
    /// The mode a two-mode fleet host is in, on that host and relative to its home: written by its mode switch and read by fleet-run
    /// too. Beside the inventory, so it is named here with it.
    /// </summary>
    public const string FleetHostModeFile = ".config/fleet/host-mode";

    /// <summary>
    /// The fleet's machine inventory (docs/features/fleet-allocation.md): <c>~/.config/fleet/machines.kdl</c>,
    /// owned and deployed by dev-setup and shared with fleet-run, so it is NOT per instance and NOT under
    /// BeagleTerm's own config root. <c>FLEET_MACHINES_FILE</c> overrides it (tests), as it does for fleet-run.
    /// </summary>
    public static string FleetMachinesPath =>
        Environment.GetEnvironmentVariable("FLEET_MACHINES_FILE") is { Length: > 0 } file
            ? file
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "fleet", "machines.kdl");

    /// <summary>
    /// Where the local session daemon runs from on Windows (<see cref="ServerImage"/>): a copy of the installed
    /// daemon per build, so the install directory itself is never held by a running daemon and an install can swap
    /// it while the daemon keeps every terminal (docs/design/live-upgrade.md §10.5). Build artifacts, not data, so it
    /// is shared by every instance: the default instance's folder, never a named instance's.
    /// </summary>
    public static string ServerImageDirectory => Path.Combine(ProgramCopiesDirectoryFor(null, PathSettings.Current), ServerImagesFolderName);

    /// <summary>Where <see cref="ServerImageDirectory"/> was before <see cref="ProgramCopiesDirectoryFor(string?, PathSettings)"/>. The same place where nothing moved.</summary>
    public static string FormerServerImageDirectory => Path.Combine(DataDirectoryFor(null), ServerImagesFolderName);

    private const string ServerImagesFolderName = "server-images";

    /// <summary>The folders of program copies under each instance's <see cref="ProgramCopiesDirectoryFor(string?, PathSettings)"/>.</summary>
    internal static readonly string[] ProgramCopyFolderNames = [ServerImagesFolderName, PtyHostFolderName, RunspaceHostFolderName, PromptTableFolderName];
    public const string PtyHostFolderName = "ptyhost";
    public const string RunspaceHostFolderName = "pshost";
    private const string PromptTableFolderName = "tbl";

    /// <summary>
    /// Where this computer's copies of the program run from: the session server's, the PTY host's, the runspace host's. On
    /// Windows <c>%LOCALAPPDATA%\beagle-term\programs</c>: they are about 100 MB a build, and the data directory is in the part of
    /// a roaming profile that is copied at every sign-in. With the <c>data</c> setting, and on other systems, the data directory.
    /// <para>
    /// Not <c>%LOCALAPPDATA%\BeagleTerm</c>: that folder is the installer's, and an uninstall deletes all of it.
    /// </para>
    /// </summary>
    public static string ProgramCopiesDirectoryFor(string? instance, PathSettings settings)
        => ProgramCopiesDirectoryFor(instance, settings, OperatingSystem.IsWindows(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static string ProgramCopiesDirectoryFor(string? instance, PathSettings settings, bool windows, string localAppData)
        => settings.Get(PathSetting.Data) is null && LocalProgramsDirectoryFor(windows, localAppData) is { } programs
            ? InstanceDirectory(programs, instance)
            : DataDirectoryFor(instance, settings);

    /// <summary>
    /// Every folder that may hold program copies: where they go now, and the places they went under other settings or by an
    /// earlier build. For an uninstall, which must find them all.
    /// </summary>
    internal static IReadOnlyList<string> ProgramCopyRoots(PathSettings settings, bool windows, string localAppData) =>
        [.. new[] { LocalProgramsDirectoryFor(windows, localAppData), DataDirectoryFor(null, settings), ConfigRoot }.OfType<string>().Distinct()];

    private static string? LocalProgramsDirectoryFor(bool windows, string localAppData) =>
        windows && localAppData.Length > 0 ? Path.Combine(localAppData, LocalFolderName, "programs") : null;

    /// <summary>BeagleTerm's own folder under <c>%LOCALAPPDATA%</c>.</summary>
    private const string LocalFolderName = "beagle-term";

    public static string DataDirectoryFor(string? instance, PathSettings settings)
        => InstanceDirectory(settings.Get(PathSetting.Data)?.Value ?? ConfigRoot, instance);

    /// <summary>Photino's own default web view folder: <c>%LOCALAPPDATA%\Photino</c> (WebView2 adds <c>EBWebView</c>).</summary>
    public const string HistoricalWebViewFolderName = "Photino";

    /// <summary>
    /// The window's web view data folder: WebView2's user data folder on Windows (cookies, local storage,
    /// IndexedDB, caches, the browser process's lock). The page's UI state lives here, so it is per instance.
    /// <para>
    /// Every copy used to share Photino's default, <c>%LOCALAPPDATA%\Photino</c>. WebView2 lets two processes share a
    /// folder only when they create it with the same options, so a second copy started with different ones failed to
    /// create its web view and then died with an access violation in <c>Photino_SendWebMessage</c>; and UI storage
    /// leaked between instances. The DEFAULT instance keeps that historical folder, so the installed app keeps the UI
    /// state it already has (nothing to migrate). A named instance gets <c>webview</c> under its own data directory
    /// (<see cref="DataDirectoryFor(string?, PathSettings)"/>), so it moves with the <c>data</c> setting like the
    /// rest of the instance.
    /// </para>
    /// </summary>
    /// <param name="localAppData">The user's local application data folder (<c>%LOCALAPPDATA%</c>, <c>~/.local/share</c>).</param>
    public static string WebViewDataDirectoryFor(string? instance, PathSettings settings, string localAppData)
        => string.Equals(Normalize(instance), DefaultInstance, StringComparison.Ordinal)
            ? Path.Combine(localAppData, HistoricalWebViewFolderName)
            : Path.Combine(DataDirectoryFor(instance, settings), "webview");

    /// <summary>This instance's <see cref="WebViewDataDirectoryFor(string?, PathSettings, string)"/>.</summary>
    public static string WebViewDataDirectory(PathSettings settings)
        => WebViewDataDirectoryFor(InstanceName, settings,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>
    /// Where the web view keeps its HTTP cache. WebView2 has it in its data folder; WebKitGTK (measured with 2.52) and WKWebView take
    /// no folder from Photino and name one after the program, for all instances together.
    /// </summary>
    public static IReadOnlyList<string> WebViewHttpCaches(PathSettings settings)
    {
        if (OperatingSystem.IsWindows())
        {
            var profile = Path.Combine(WebViewDataDirectory(settings), "EBWebView", "Default");
            return [Path.Combine(profile, "Cache"), Path.Combine(profile, "Code Cache")];
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return [Path.Combine(home, "Library", "Caches", "BeagleTerm", "WebKit", "NetworkCache"),
                Path.Combine(home, "Library", "Caches", "com.standardbeagle.beagleterm.launcher", "WebKit", "NetworkCache")];
        var caches = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } set && Path.IsPathRooted(set) ? set : Path.Combine(home, ".cache");
        return [Path.Combine(caches, "BeagleTerm", "WebKitCache")];
    }

    /// <summary>
    /// <paramref name="root"/> for the default instance, <c>root/instances/&lt;name&gt;</c> for a
    /// named one: the rule every per-instance location follows, defaults and configured roots alike,
    /// so moving a root never makes two instances share a directory.
    /// </summary>
    public static string InstanceDirectory(string root, string? instance)
    {
        var name = Normalize(instance);
        return string.Equals(name, DefaultInstance, StringComparison.Ordinal)
            ? root
            : Path.Combine(root, "instances", name);
    }

    // ---- the locations a user can move (PathSettings). Each says its default where it is decided. ----

    /// <summary>
    /// The configured runtime root (the <c>runtime</c> setting), or null for the default rules in
    /// <see cref="SocketPathBuilder"/>. Sockets for a named instance go in <c>&lt;root&gt;/&lt;name&gt;</c>
    /// — one level, not <c>instances/&lt;name&gt;</c>, because every byte of this path counts against
    /// a socket's 100.
    /// </summary>
    public static string? RuntimeRoot(PathSettings settings) => settings.Get(PathSetting.Runtime)?.Value;

    /// <summary>
    /// Where this instance's control socket discovery file (<c>control.json</c>) lives:
    /// <see cref="InstanceDirectory"/> under the <c>state</c> setting, else under
    /// <c>$XDG_STATE_HOME/beagle-term</c>, else <c>~/.local/state/beagle-term</c>.
    /// <para>
    /// It used to be one directory for every instance, so the last window to start - the installed
    /// app, a dev build, an E2E backend - overwrote the others' <c>control.json</c>, and
    /// <c>bctl</c> under one instance drove another's window. The default instance keeps the
    /// historical path. bctl mirrors this (<c>stateDir</c>, paths.go).
    /// </para>
    /// </summary>
    public static string StateDirectoryFor(string? instance, PathSettings settings)
        => InstanceDirectory(StateRoot(settings, Environment.GetEnvironmentVariable("XDG_STATE_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), instance);

    /// <summary>This instance's <see cref="StateDirectoryFor"/>.</summary>
    public static string StateDirectory(PathSettings settings) => StateDirectoryFor(InstanceName, settings);

    /// <summary>
    /// The web host's single-instance lock (<c>BeagleTerm --serve</c>): one per instance, in its state
    /// directory. Held for the life of the process, so a second web host on the instance refuses to start.
    /// </summary>
    public static string WebLockPathFor(string? instance, PathSettings settings)
        => Path.Combine(StateDirectoryFor(instance, settings), "web.lock");

    /// <summary>
    /// What a running web host publishes about itself (pid, port, url) beside its lock, for
    /// <c>bctl web status|stop</c> (<c>tools/bctl/web.go</c> reads the same path).
    /// </summary>
    public static string WebInfoPathFor(string? instance, PathSettings settings)
        => Path.Combine(StateDirectoryFor(instance, settings), "web.json");

    /// <summary>
    /// The web host's Web Push keys (W6): the VAPID key, sealed under a key the platform's key protector keeps.
    /// Under the instance's data directory, owner-only; nothing else reads it.
    /// </summary>
    public static string WebPushDirectoryFor(string? instance, PathSettings settings)
        => Path.Combine(DataDirectoryFor(instance, settings), "web-push");

    /// <summary>
    /// The key this window signs the user's own requests with, and its public half
    /// (<see cref="BeagleTerm.Secrets.WindowGrantKey"/>). Under the instance's data directory, owner-only.
    /// </summary>
    public static string WindowKeyDirectoryFor(string? instance, PathSettings settings)
        => Path.Combine(DataDirectoryFor(instance, settings), "window-key");

    /// <summary>The state root before the instance is applied. Pure: the environment is passed in.</summary>
    public static string StateRoot(PathSettings settings, string? xdgStateHome, string homeDirectory)
    {
        if (settings.Get(PathSetting.State) is { } configured) return configured.Value;
        var stateDir = string.IsNullOrEmpty(xdgStateHome) ? Path.Combine(homeDirectory, ".local", "state") : xdgStateHome;
        return Path.Combine(stateDir, "beagle-term");
    }

    /// <summary>
    /// The window's debug-log directory for <paramref name="instance"/>: under the <c>logs</c>
    /// setting when there is one, else <c>%LOCALAPPDATA%\beagle-term\logs</c> (<c>~/.local/share/beagle-term</c>).
    /// Not <c>%APPDATA%</c>, where it was: a company may copy that folder at every sign-in or keep it on a network share,
    /// and then every line goes over the network (<see cref="FormerLogDirectoryFor"/>).
    /// <c>BEAGLE_DEBUG_LOG_DIR</c> (exact, test hosts) is the caller's to apply first.
    /// </summary>
    public static string LogDirectoryFor(string? instance, PathSettings settings)
        => LogDirectoryFor(instance, settings, WindowsLogRoot);

    internal static string LogDirectoryFor(string? instance, PathSettings settings, string? windowsLogRoot)
        => InstanceDirectory(settings.Get(PathSetting.Logs)?.Value
            ?? windowsLogRoot
            ?? (OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BeagleTerm")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "beagle-term")), instance);

    /// <summary>Where logs go on Windows without the <c>logs</c> setting; null elsewhere, and for an account without a local folder.</summary>
    private static string? WindowsLogRoot
        => OperatingSystem.IsWindows() && Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } local
            ? Path.Combine(local, LocalFolderName, "logs")
            : null;

    /// <summary>
    /// The folder an earlier build kept the window's debug logs in, or null when they never moved. Nothing is written there
    /// any more, but its files still end by the same age rule.
    /// </summary>
    public static string? FormerLogDirectoryFor(string? instance, PathSettings settings)
        => settings.Get(PathSetting.Logs) is null && WindowsLogRoot is not null
            ? LogDirectoryFor(instance, settings, windowsLogRoot: null)
            : null;

    /// <summary>
    /// The session server's log: <paramref name="exactOverride"/> (<c>BEAGLE_SERVER_LOG</c>) when
    /// set; beside the window's logs on Windows, and where the <c>logs</c> setting moved them; else
    /// <c>~/&lt;ServerDirNameFor&gt;/server.log</c>, the place host scripts know (<c>RemoteHostLayout.ServerLogPath</c>).
    /// </summary>
    public static string ServerLogPathFor(string? exactOverride, string? instance, string homeDirectory, PathSettings settings)
        => ServerLogPathFor(exactOverride, instance, homeDirectory, settings, WindowsLogRoot);

    internal static string ServerLogPathFor(string? exactOverride, string? instance, string homeDirectory, PathSettings settings, string? windowsLogRoot)
    {
        if (!string.IsNullOrWhiteSpace(exactOverride))
            return Path.GetFullPath(exactOverride.Trim());
        if (settings.Get(PathSetting.Logs) is not null || windowsLogRoot is not null)
            return Path.Combine(LogDirectoryFor(instance, settings, windowsLogRoot), ServerLogFileName);
        return Path.Combine(homeDirectory, ServerDirNameFor(instance), ServerLogFileName);
    }

    /// <summary>The file an earlier build kept the session server's log in, or null when it never moved: <see cref="FormerLogDirectoryFor"/>'s twin.</summary>
    public static string? FormerServerLogPathFor(string? exactOverride, string? instance, string homeDirectory, PathSettings settings)
        => string.IsNullOrWhiteSpace(exactOverride) && settings.Get(PathSetting.Logs) is null && WindowsLogRoot is not null
            ? ServerLogPathFor(null, instance, homeDirectory, settings, windowsLogRoot: null)
            : null;

    /// <summary>Crash reports: the <c>crash</c> setting, else <c>%LOCALAPPDATA%\beagle-term</c> (and its XDG equivalent).</summary>
    public static string CrashDirectory(PathSettings settings)
        => settings.Get(PathSetting.Crash)?.Value
           ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LocalFolderName);

    /// <summary>This instance's <see cref="ScreensDirectoryFor"/>.</summary>
    public static string ScreensDirectory => ScreensDirectoryFor(InstanceName, PathSettings.Current);

    /// <summary>
    /// The encrypted last lines of each terminal, and the key they are under: a folder of its own under the <c>screens</c>
    /// setting, else under <c>%LOCALAPPDATA%\beagle-term</c>, which neither roams nor syncs and which an uninstall leaves.
    /// The server deletes what its restart record does not name, so data kept elsewhere (the <c>data</c> setting) has its own folder.
    /// </summary>
    public static string ScreensDirectoryFor(string? instance, PathSettings settings)
    {
        var root = settings.Get(PathSetting.Screens)?.Value
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "beagle-term");
        var name = settings.Get(PathSetting.Data) is { } data
            ? "screens-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(data.Value))))[..8]
            : "screens";
        return Path.Combine(InstanceDirectory(root, instance), name);
    }

    /// <summary>
    /// This instance's transcript directory, or null when transcripts are off. <c>BEAGLE_TRANSCRIPT_DIR</c>
    /// names the exact directory (an in-process test daemon is pointed at its own); the file's
    /// <c>transcripts</c> key is a root like the others; the default is the instance's data directory.
    /// </summary>
    public static string? TranscriptDirectoryFor(string? instance, PathSettings settings)
    {
        if (settings.Get(PathSetting.Transcripts) is { } configured)
        {
            if (configured.Value == PathSettings.Off) return null;
            return IsExact(configured, PathSetting.Transcripts) ? configured.Value : InstanceDirectory(configured.Value, instance);
        }
        return Path.Combine(DataDirectoryFor(instance, settings), "transcripts");
    }

    /// <summary>The configured command-history FILE, or null for PSReadLine's own default.</summary>
    public static string? HistoryFile(PathSettings settings) => settings.Get(PathSetting.History)?.Value;

    /// <summary>The plugins directory: the <c>plugins</c> setting, else <c>~/.beagleterm/plugins</c>.</summary>
    public static string PluginsDirectory(PathSettings settings)
        => settings.Get(PathSetting.Plugins)?.Value
           ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beagleterm", "plugins");

    /// <summary>
    /// Installed UI actions (docs/features/ui-actions.md): one <c>&lt;id&gt;.json</c> each in <c>actions</c> under the plugins
    /// directory, so they follow the <c>plugins</c> setting. Not per instance: like plugins, they are the user's.
    /// </summary>
    public static string ActionsDirectory(PathSettings settings) => Path.Combine(PluginsDirectory(settings), "actions");

    /// <summary>
    /// The user's own tool config (docs/features/project-config.md): <c>*.kdl</c> in <c>~/.beagleterm/config</c>,
    /// beside <c>~/.beagleterm/plugins</c> — the same schema as a repository's <c>.beagleterm/</c>, and trusted
    /// because it is the user's. Not per instance (the user's configuration, like templates), and read by the
    /// daemon of the host the terminal runs on: a WSL/SSH host's config is that host's files.
    /// </summary>
    public static string UserToolConfigDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beagleterm", "config");

    /// <summary>
    /// Agent templates (<c>docs/guides/agent-templates.md</c>), one <c>&lt;name&gt;.kdl</c> each: the
    /// <c>templates</c> folder under the data ROOT — the <c>data</c> setting, else <c>~/.config/beagleterm</c>.
    /// Not per instance, on purpose: a template is the user's configuration, like <c>paths.conf</c>, so
    /// the installed app, a dev build and every named instance on one host start the same reviewer.
    /// It is a subfolder of an existing setting rather than a setting of its own; moving <c>data</c>
    /// moves it. Read by the daemon of the host that runs the agent — a WSL/SSH host's templates
    /// are that host's files.
    /// </summary>
    public static string TemplatesDirectory(PathSettings settings)
        => Path.Combine(settings.Get(PathSetting.Data)?.Value ?? ConfigRoot, TemplatesDirectoryName);

    /// <summary>The folder name <see cref="TemplatesDirectory"/> uses.</summary>
    public const string TemplatesDirectoryName = "templates";

    /// <summary>
    /// The add-ons that start with this instance's session server (docs/features/addons.md): <c>addons.kdl</c> in the
    /// instance's data directory — <c>~/.config/beagleterm/addons.kdl</c> for the installed app, and
    /// <c>instances/&lt;name&gt;/addons.kdl</c> for a named one, so a dev build or an E2E run never starts the user's
    /// add-ons a second time beside the installed app's daemon. Read and written by the daemon of the host it is on.
    /// </summary>
    public static string AddonsConfigPathFor(string? instance, PathSettings settings)
        => Path.Combine(DataDirectoryFor(instance, settings), AddonsFileName);

    /// <summary>This instance's <see cref="AddonsConfigPathFor"/>.</summary>
    public static string AddonsConfigPath => AddonsConfigPathFor(InstanceName, PathSettings.Current);

    /// <summary>
    /// What the daemon last saw of each add-on (its last state, last error, and which problems it has already told the
    /// user about), beside <see cref="AddonsConfigPath"/>: a restart keeps the history Settings shows and does not say
    /// the same thing twice.
    /// </summary>
    public static string AddonsStatePathFor(string? instance, PathSettings settings)
        => Path.Combine(DataDirectoryFor(instance, settings), AddonsStateFileName);

    /// <summary>The file names <see cref="AddonsConfigPathFor"/> and <see cref="AddonsStatePathFor"/> use.</summary>
    public const string AddonsFileName = "addons.kdl";
    public const string AddonsStateFileName = "addons-state.json";

    /// <summary>
    /// The services this instance's session server keeps running (docs/features/services.md): <c>services.kdl</c> beside
    /// <see cref="AddonsConfigPathFor"/>, and by the same rule one per instance.
    /// </summary>
    public static string ServicesConfigPathFor(string? instance, PathSettings settings)
        => Path.Combine(DataDirectoryFor(instance, settings), ServicesFileName);

    /// <summary>What the daemon last saw of each service, as <see cref="AddonsStatePathFor"/> is of each add-on.</summary>
    public static string ServicesStatePathFor(string? instance, PathSettings settings)
        => Path.Combine(DataDirectoryFor(instance, settings), ServicesStateFileName);

    public const string ServicesFileName = "services.kdl";
    public const string ServicesStateFileName = "services-state.json";

    /// <summary>
    /// <c>plugins.kdl</c>: inside a configured plugins directory, else beside the default one
    /// (<c>~/.beagleterm/plugins.kdl</c>, where it has always been).
    /// </summary>
    public static string PluginsConfigPath(PathSettings settings)
        => settings.Get(PathSetting.Plugins) is { } configured
            ? Path.Combine(configured.Value, "plugins.kdl")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beagleterm", "plugins.kdl");

    /// <summary>
    /// Every location this process uses, with where each came from — what <c>--paths</c> prints, so
    /// "where did it put that?" is answered by the code that decides it rather than by reading it.
    /// </summary>
    public static IReadOnlyList<(string Name, string? Path, string Source)> Describe(PathSettings settings)
    {
        var instance = InstanceName;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Src(PathSetting s) => settings.Get(s)?.Source ?? "default";
        return
        [
            ("settings file", settings.FilePath, File.Exists(settings.FilePath) ? "present" : "absent"),
            ("instance", instance, Environment.GetEnvironmentVariable(InstanceVariable) is { Length: > 0 } ? InstanceVariable : "default"),
            ("runtime", Path.GetDirectoryName(SocketPathBuilder.Build("session-server")), Src(PathSetting.Runtime)),
            ("data", DataDirectoryFor(instance, settings), Src(PathSetting.Data)),
            ("program copies", ProgramCopiesDirectoryFor(instance, settings), Src(PathSetting.Data)),
            ("state", StateDirectoryFor(instance, settings), Src(PathSetting.State)),
            ("logs", LogDirectoryFor(instance, settings), Src(PathSetting.Logs)),
            ("server log", ServerLogPathFor(Environment.GetEnvironmentVariable("BEAGLE_SERVER_LOG"), instance, home, settings),
                Environment.GetEnvironmentVariable("BEAGLE_SERVER_LOG") is { Length: > 0 } ? "BEAGLE_SERVER_LOG" : Src(PathSetting.Logs)),
            ("crash", CrashDirectory(settings), Src(PathSetting.Crash)),
            ("screens", ScreensDirectoryFor(instance, settings), Src(PathSetting.Screens)),
            ("transcripts", TranscriptDirectoryFor(instance, settings) ?? "(off)", Src(PathSetting.Transcripts)),
            ("history", HistoryFile(settings) ?? "(PSReadLine default)", Src(PathSetting.History)),
            ("plugins", PluginsDirectory(settings), Src(PathSetting.Plugins)),
            ("templates", TemplatesDirectory(settings), Src(PathSetting.Data)),
            ("tool config", UserToolConfigDirectory(), "default"),
            ("add-ons", AddonsConfigPathFor(instance, settings), Src(PathSetting.Data)),
            ("services", ServicesConfigPathFor(instance, settings), Src(PathSetting.Data)),
            ("webview", WebViewDataDirectory(settings), IsDefaultInstance ? "default (Photino's)" : Src(PathSetting.Data)),
            ("temp", Path.GetTempPath(), "TEMP/TMPDIR"),
        ];
    }

    private static bool IsExact(ConfiguredPath value, PathSetting setting)
    {
        var info = PathSettings.InfoFor(setting);
        return info.ExactVariable && value.Source == info.Variable;
    }

    /// <summary>The desktops/profiles/history database for this instance.</summary>
    public static string SessionDatabasePath => Path.Combine(DataDirectory, "sessions.db");

    public static string SessionDatabasePathFor(string? instance)
        => SessionDatabasePathFor(instance, PathSettings.Current);

    public static string SessionDatabasePathFor(string? instance, PathSettings settings)
        => Path.Combine(DataDirectoryFor(instance, settings), "sessions.db");

    /// <summary>
    /// The session server's own directory under the home of the account it runs as:
    /// <c>.beagle-term</c> for the default instance (the historical path), <c>.beagle-term-&lt;name&gt;</c>
    /// for a named one. On a WSL/SSH host it is the install directory (payload, version markers);
    /// everywhere it holds the daemon's log (<see cref="ServerLogFileName"/>).
    ///
    /// <para>
    /// The rule lives here, not in <c>RemoteHostLayout</c> that publishes it to host scripts, because
    /// the daemon has to apply it to itself — it is what decides where the daemon logs, and the
    /// daemon cannot see the GUI's layout. One rule, two readers: they cannot drift apart.
    /// </para>
    /// </summary>
    public static string ServerDirNameFor(string? instance)
    {
        var name = Normalize(instance);
        return string.Equals(name, DefaultInstance, StringComparison.Ordinal)
            ? DefaultServerDirName
            : $"{DefaultServerDirName}-{name}";
    }

    /// <summary>The default instance's <see cref="ServerDirNameFor"/>.</summary>
    public const string DefaultServerDirName = ".beagle-term";

    /// <summary>
    /// The daemon's log, inside <see cref="ServerDirNameFor"/> — the same name for every instance,
    /// because the directory is already the instance's own.
    /// </summary>
    public const string ServerLogFileName = "server.log";
}
