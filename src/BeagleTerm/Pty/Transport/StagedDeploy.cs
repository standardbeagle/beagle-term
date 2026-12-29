using System.Globalization;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The host side of a session-server upgrade, for both transports: stage the new payload BESIDE the
/// running install, verify it, and only then stop the old daemon and swap the directories by
/// rename. A failure anywhere leaves the previous install — and, until the swap, the previous
/// daemon — exactly as it was.
///
/// <para>
/// It replaced an in-place upgrade: stop the daemon, empty the install directory, unpack the tar
/// into it, write the marker. A network drop during the upload, a full disk during the unpack or a
/// corrupt archive left the host with no daemon and a half-empty install, and nothing rolled back,
/// so the host was down until a later connect managed a whole redeploy.
/// </para>
///
/// <para>The sequence on the host, each step only if the previous one succeeded:</para>
/// <list type="number">
///   <item><b>Recover</b> an install a killed deploy had moved aside (the install directory is
///     missing and a <c>.previous-*</c> sibling exists), then <b>sweep</b> this instance's staging
///     directories, previous installs and uploads left untouched for <see cref="StaleMinutes"/>.</item>
///   <item><b>Space preflight</b>: <c>df -Pk "$HOME"</c> must show room for the unpacked payload
///     (plus the upload, when it has not been made yet) and a margin
///     (<see cref="RequiredKb"/>). Fails naming the shortfall, before anything is touched.</item>
///   <item><b>Stage</b>: unpack into <c>&lt;install&gt;.staging-&lt;token&gt;</c>, rename the SC
///     apphost, drop symbol files.</item>
///   <item><b>Verify</b>: the server file the flavor runs exists (SC: executable), and the staged
///     server answers <c>--version</c> (only where <c>timeout</c> exists; a timeout is inconclusive,
///     a crash or a wrong answer fails). Then the version marker is written INTO staging, so it
///     appears with the payload in one rename.</item>
///   <item><b>Swap</b> (a separate script, after the transport has stopped what it must): stop the
///     daemon by its pid file, rename the install to <c>.previous-&lt;token&gt;</c>, rename staging
///     into place, move the previous install's logs across, delete the previous install and the
///     upload. If the staging rename fails the previous install is renamed back.</item>
/// </list>
///
/// <para>
/// Every script reports on stdout in <c>BEAGLE_DEPLOY*</c> lines (<see cref="Parse"/>) and never
/// <c>exit</c>s, so a transport can compose it with the daemon start in one exec and decide from
/// <c>$_DS</c> whether there is an install to start. Paths are built from
/// <see cref="RemoteHostLayout"/> (siblings of the install directory in <c>$HOME</c>, so every
/// rename stays on one filesystem); the instance name and the sanitized lock token are
/// <c>[A-Za-z0-9._-]</c>, safe inside double quotes.
/// </para>
/// </summary>
internal static class StagedDeploy
{
    /// <summary>Progress line: <c>STAGED</c> after a verified stage, <c>INSTALLED</c> after a swap, <c>SPACE_OK</c> after a preflight.</summary>
    internal const string Marker = "BEAGLE_DEPLOY=";

    /// <summary>A failed step: <c>&lt;stage&gt; &lt;detail&gt;</c>.</summary>
    internal const string FailedMarker = "BEAGLE_DEPLOY_FAILED=";

    /// <summary>After a failed swap: <c>kept</c> (the previous install is in place) or <c>broken</c>.</summary>
    internal const string RollbackMarker = "BEAGLE_DEPLOY_ROLLBACK=";

    /// <summary>Something that did not fail the deploy but must be logged (a cleanup that failed).</summary>
    internal const string WarnMarker = "BEAGLE_DEPLOY_WARN=";

    /// <summary>A line the staged server (or the loader) printed when it would not run. For the log; classified by <see cref="HostSetup.Diagnose"/>.</summary>
    internal const string OutputMarker = "BEAGLE_DEPLOY_OUT=";

    /// <summary>A line of the host's <c>/etc/os-release</c>, sent with a server that would not run.</summary>
    internal const string OsMarker = "BEAGLE_HOST_OS=";

    /// <summary>Prints the lines of <c>/etc/os-release</c> that choose a package manager, each behind <see cref="OsMarker"/>.</summary>
    internal const string HostOsScript =
        "sed -n -e 's/^ID=/" + OsMarker + "&/p' -e 's/^ID_LIKE=/" + OsMarker + "&/p' -e 's/^VERSION_ID=/" + OsMarker + "&/p' " +
        "/etc/os-release 2>/dev/null";

    /// <summary>The bound on <see cref="OutputMarker"/> text: far above any crash report of the runtime's.</summary>
    internal const int MaxOutputBytes = 64 * 1024;

    /// <summary>Age after which another deploy's staging, previous install or upload is abandoned.</summary>
    internal const int StaleMinutes = 10;

    /// <summary>The floor of the free-space margin above the payload itself.</summary>
    internal const long MarginFloorBytes = 64L * 1024 * 1024;

    /// <summary>How long the staged server gets to answer <c>--version</c>.</summary>
    internal const int VersionCheckSeconds = 15;

    internal const string ServerBinaryName = "workspace-server";
    internal const string ServerDllName = "BeagleTerm.SessionServer.dll";

    /// <summary>The version marker file for a flavor (never both: the FD/SC markers are separate).</summary>
    internal static string MarkerFileName(bool useFd) => useFd ? ".version-fd" : ".version";

    /// <summary>The file the flavor's daemon runs from.</summary>
    internal static string ServerFileName(bool useFd) => useFd ? ServerDllName : ServerBinaryName;

    // ---- sizes -------------------------------------------------------------------------------

    /// <summary>
    /// The space the unpacked payload takes (<see cref="ServerDeployment.EmbeddedServerFiles"/>):
    /// each file rounded up to a 4 KiB block, plus a block per directory.
    /// </summary>
    internal static long MeasureUnpackedBytes(string embeddedDir)
    {
        const long block = 4096;
        long total = 0;
        var directories = new HashSet<string>(StringComparer.Ordinal) { "" };
        foreach (var (path, size) in ServerDeployment.EmbeddedServerFiles(embeddedDir))
        {
            total += (size + block - 1) / block * block;
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
                directories.Add(path[..slash]);
        }
        return total + directories.Count * block;
    }

    /// <summary>
    /// KiB the host must have free: <paramref name="unpackedBytes"/> + <paramref name="extraBytes"/>
    /// (the upload, when it is still to come) + a margin of 10% or <see cref="MarginFloorBytes"/>,
    /// whichever is larger.
    /// </summary>
    internal static long RequiredKb(long unpackedBytes, long extraBytes = 0)
    {
        var need = Math.Max(0, unpackedBytes) + Math.Max(0, extraBytes);
        var margin = Math.Max(MarginFloorBytes, need / 10);
        return (need + margin + 1023) / 1024;
    }

    // ---- scripts -----------------------------------------------------------------------------

    /// <summary>Sets <c>$_D</c> (install), <c>$_ST</c> (staging) and <c>$_BK</c> (previous install) for one deploy.</summary>
    internal static string PathsScript(RemoteHostLayout layout, string token) =>
        $"_D=\"$HOME/{layout.ServerDirName}\"; " +
        $"_ST=\"$HOME/{layout.StagingDirName(token)}\"; " +
        $"_BK=\"$HOME/{layout.PreviousDirName(token)}\"";

    /// <summary>
    /// Recovers an install a killed deploy left moved aside, then removes this instance's stale
    /// staging directories, previous installs and uploads (and pre-staging uploads inside the
    /// install directory). Never removes <c>$_TAR</c> (this deploy's own upload) or anything
    /// younger than <see cref="StaleMinutes"/>. Requires <see cref="PathsScript"/>.
    /// </summary>
    internal static string SweepScript(RemoteHostLayout layout)
    {
        var previous = $"\"$HOME\"/{layout.PreviousDirGlob}";
        return
            // A deploy killed between its two renames left NO install and the old one under
            // .previous-*: put it back before anything could sweep it.
            $"if [ ! -e \"$_D\" ]; then for _p in {previous}; do " +
            "if [ -d \"$_p\" ] && mv \"$_p\" \"$_D\" 2>/dev/null; then " +
            $"echo '{WarnMarker}restored an install a killed deploy had moved aside'; break; fi; done; fi; " +
            $"for _p in \"$HOME\"/{layout.StagingDirGlob} {previous} \"$HOME\"/{layout.UploadFileGlob}; do " +
            "[ -e \"$_p\" ] || continue; " +
            "[ \"$_p\" = \"${_TAR:-}\" ] && continue; " +
            $"[ -n \"$(find \"$_p\" -maxdepth 0 -mmin +{StaleMinutes} 2>/dev/null)\" ] || continue; " +
            $"rm -rf \"$_p\" 2>/dev/null || echo \"{WarnMarker}could not remove stale $(basename \"$_p\")\"; " +
            "done; " +
            // Uploads from builds that still uploaded into the install directory.
            $"[ -d \"$_D\" ] && find \"$_D\" -maxdepth 1 -name '{LegacyUploadPrefix}*' -mmin +{StaleMinutes} -exec rm -f {{}} + 2>/dev/null; :";
    }

    /// <summary>The name prefix uploads had when they went INTO the install directory.</summary>
    internal const string LegacyUploadPrefix = ".workspace-server-deploy";

    /// <summary>
    /// Sets <c>$_F</c> to a space failure when <c>$HOME</c>'s filesystem has less than
    /// <paramref name="requiredKb"/> KiB free. A host whose <c>df</c> cannot be read is not
    /// blocked (warned instead): not being able to measure is not proof there is no room.
    /// </summary>
    internal static string SpaceCheckScript(long requiredKb) =>
        "_AV=$(df -Pk \"$HOME\" 2>/dev/null | awk 'NR==2 {print $4}'); " +
        "case \"$_AV\" in ''|*[!0-9]*) " +
        $"echo \"{WarnMarker}could not read the free space in $HOME; not checked\"; _AV=;; esac; " +
        $"if [ -z \"$_F\" ] && [ -n \"$_AV\" ] && [ \"$_AV\" -lt {requiredKb} ]; then " +
        $"_F=\"space need_kb={requiredKb} free_kb=$_AV path=$HOME\"; fi";

    /// <summary>
    /// The standalone preflight a transport runs BEFORE it uploads anything: sweep, then the space
    /// check. Prints <c>BEAGLE_DEPLOY=SPACE_OK</c> or a failure.
    /// </summary>
    internal static string PreflightScript(RemoteHostLayout layout, string token, long requiredKb, string? tarWord = null) =>
        $"{{ {PathsScript(layout, token)}; _F=; " +
        (tarWord is null ? "_TAR=; " : $"_TAR={tarWord}; ") +
        SweepScript(layout) + "; " +
        SpaceCheckScript(requiredKb) + "; " +
        $"if [ -z \"$_F\" ]; then echo '{Marker}SPACE_OK'; else echo \"{FailedMarker}$_F\"; fi; }}";

    /// <param name="layout">The instance's layout.</param>
    /// <param name="token">The deploy lock's token: names staging and the previous install.</param>
    /// <param name="tarSetup">Shell that sets <c>$_TAR</c> to the archive's path on the host and fails when it cannot.</param>
    /// <param name="removeTar">True when the archive is this deploy's upload, to be removed whatever happens.</param>
    /// <param name="useFd">The flavor: which server file to verify and which marker to write.</param>
    /// <param name="localHash">The payload's hash, the marker's content.</param>
    /// <param name="requiredKb">Free KiB needed (<see cref="RequiredKb"/>).</param>
    /// <param name="dotnetWord">FD only: the <c>dotnet</c> to run the staged DLL with (a shell word); null skips the run check.</param>
    /// <param name="changedOnly">The archive holds only what the install lacks (<see cref="ChangedFilesUpload"/>): the rest is copied from it, and the whole set is proven.</param>
    internal sealed record PrepareSpec(
        RemoteHostLayout Layout, string Token, string TarSetup, bool RemoveTar, bool UseFd,
        string? LocalHash, long RequiredKb, string? DotnetWord, bool ChangedOnly = false);

    /// <summary>
    /// Sweep, space preflight, stage and verify — nothing that touches the running install or its
    /// daemon. Leaves <c>$_DS=staged</c> and prints <c>BEAGLE_DEPLOY=STAGED</c> on success; on
    /// failure prints the failure and removes staging (and the upload, when it is ours).
    /// </summary>
    internal static string PrepareScript(PrepareSpec spec)
    {
        var marker = MarkerFileName(spec.UseFd);
        var serverFile = ServerFileName(spec.UseFd);
        var removeTar = spec.RemoveTar
            ? $"[ -n \"$_TAR\" ] && {{ rm -f \"$_TAR\" 2>/dev/null || echo \"{WarnMarker}could not remove the upload\"; }}; "
            : string.Empty;

        // `cmd || _F=…` guarded by `[ -z "$_F" ]`: the first failure wins and every later step is
        // skipped, without an `exit` that would end a composed script before its report.
        static string Step(string command, string failure) =>
            $"if [ -z \"$_F\" ]; then {command} || _F={PosixShell.Quote(failure)}; fi; ";

        var runCheck = RunCheckScript(spec.UseFd ? spec.DotnetWord : null, spec.UseFd);

        return
            $"{{ {PathsScript(spec.Layout, spec.Token)}; _DS=failed; _F=; _TAR=; " +
            $"if ! {{ {spec.TarSetup}; }}; then _F='upload the payload is not readable on the host'; fi; " +
            SweepScript(spec.Layout) + "; " +
            SpaceCheckScript(spec.RequiredKb) + "; " +
            // tar's own complaint (disk full, corrupt archive) is kept for the log, one line.
            "if [ -z \"$_F\" ]; then " +
            "if ! _E=$(rm -rf \"$_ST\" && mkdir -p \"$_ST\" && tar xzf \"$_TAR\" -C \"$_ST\" 2>&1); then " +
            "_F=\"extract $(printf '%s' \"$_E\" | tr '\\n' ' ' | cut -c1-300)\"; fi; fi; " +
            // Before the server file gets its installed name: the proof is over the payload's own names.
            (spec.ChangedOnly ? $"if [ -z \"$_F\" ]; then {ChangedFilesUpload.AssembleScript(spec.LocalHash!)}; fi; " : string.Empty) +
            Step($"{{ if [ -f \"$_ST/BeagleTerm.SessionServer\" ]; then mv \"$_ST/BeagleTerm.SessionServer\" \"$_ST/{ServerBinaryName}\"; fi; }} && " +
                 $"{{ [ ! -f \"$_ST/{ServerBinaryName}\" ] || chmod +x \"$_ST/{ServerBinaryName}\"; }} && " +
                 "rm -f \"$_ST\"/*.pdb",
                 "extract the staged files could not be prepared") +
            Step(spec.UseFd ? $"[ -f \"$_ST/{serverFile}\" ]" : $"[ -f \"$_ST/{serverFile}\" ] && [ -x \"$_ST/{serverFile}\" ]",
                 $"verify the payload has no {serverFile}") +
            runCheck +
            // Written inside staging: it becomes visible together with the payload, in the swap's
            // one rename, so no reader ever sees the new hash over anything but the new payload.
            Step($"echo {PosixShell.Quote(spec.LocalHash ?? string.Empty)} > \"$_ST/{marker}.tmp\" && mv -f \"$_ST/{marker}.tmp\" \"$_ST/{marker}\"",
                 "extract the version marker could not be written") +
            $"if [ -z \"$_F\" ]; then _DS=staged; echo '{Marker}STAGED'; else " +
            $"echo \"{FailedMarker}$_F\"; " +
            $"rm -rf \"$_ST\" 2>/dev/null || echo \"{WarnMarker}could not remove the staging directory\"; " +
            removeTar +
            "fi; }";
    }

    /// <summary>
    /// Runs the staged server's <c>--version</c> where the host has <c>timeout</c>. A crash or an
    /// answer that is not the session server's fails the stage (a payload whose runtime cannot be
    /// resolved is caught here, before the working daemon is stopped); running out of time is only
    /// a warning, since a slow cold start proves nothing.
    /// </summary>
    private static string RunCheckScript(string? dotnetWord, bool useFd)
    {
        if (useFd && dotnetWord is null) return string.Empty;
        var command = useFd
            ? $"{dotnetWord} \"$_ST/{ServerDllName}\""
            : $"\"$_ST/{ServerBinaryName}\"";
        return
            "if [ -z \"$_F\" ] && command -v timeout >/dev/null 2>&1; then " +
            // The mode the daemon will start in on this host, so what is proven here is what runs.
            HostIcu.LaunchWordsScript("$_ST") +
            $"_rv() {{ _V=$(timeout {VersionCheckSeconds} env {DaemonLaunchEnvironment.DisableDebugger} $_GENV {command} --version </dev/null 2>&1); _RC=$?; }}; _rv; " +
            // An ICU the probe saw and the runtime refused (too old, half installed): the fallback, remembered in the install.
            $"if [ -z \"$_GENV\" ] && [ $_RC -ne 0 ] && printf '%s' \"$_V\" | grep -q '{HostIcu.MissingMessage}'; then " +
            $"_GENV='{GlobalizationFallback.LaunchWords}'; _rv; [ $_RC -eq 0 ] && : > \"$_ST/{HostIcu.UnusableMarkerFile}\"; fi; " +
            $"[ -n \"$_GENV\" ] && echo '{WarnMarker}no usable ICU on this host: the server runs without language-specific sorting and formatting'; " +
            $"if [ $_RC -eq 124 ]; then echo '{WarnMarker}the staged server did not answer --version in time; not checked'; " +
            "elif [ $_RC -ne 0 ] || ! printf '%s' \"$_V\" | grep -q 'beagle-session-server'; then " +
            "_F=\"verify the staged server did not run (exit $_RC)\"; " +
            // All of it, a line each: the last lines of a crash are as likely to name the cause as the first.
            $"printf '%s\\n' \"$_V\" | head -c {MaxOutputBytes} | sed 's/^/{OutputMarker}/'; " +
            HostOsScript + "; fi; " +
            "fi; ";
    }

    /// <summary>
    /// The swap, after <see cref="PrepareScript"/> staged and verified a payload: stop the daemon
    /// by its pid file (requires the socket prologue), rename the install aside, rename staging
    /// into place, carry the logs across, remove the previous install and the upload. On failure
    /// the previous install is put back. Leaves <c>$_DS</c> = <c>installed</c>, <c>kept</c> (the
    /// previous install is in place; its daemon was stopped) or <c>broken</c>.
    /// </summary>
    /// <param name="tarWord">This deploy's upload as a shell word, removed either way; null when there is none on the host.</param>
    /// <param name="liveUpgrade">
    /// The NEW server's <c>--upgrade-daemon</c> command line as shell (<see cref="LiveUpgradeCommand"/>), or
    /// null for the stop-and-restart swap. With it, a daemon that is running is NOT stopped: the
    /// directories are swapped under it (Linux keeps every open file of a renamed directory), then the
    /// new build asks it to hand its terminals over (docs/design/live-upgrade.md) and
    /// <c>BEAGLE_DEPLOY=UPGRADED</c> follows <c>INSTALLED</c>. A refused or failed upgrade falls back to
    /// the old behaviour — the daemon is stopped by its pid file, and the caller's start brings up the
    /// new one (the shutdown ledger restarts what that cuts off). A rolled-back swap leaves the old
    /// daemon serving instead of stopped.
    /// </param>
    /// <param name="liveOnly">
    /// With <paramref name="liveUpgrade"/>: a refused or failed upgrade of a SERVING daemon does not fall back to a stop.
    /// The swap is undone (the new install moved out, the previous one back in place — the daemon never noticed, Linux
    /// keeps its open files across both renames) and the daemon keeps serving; the script reports
    /// <c>BEAGLE_DEPLOY_FAILED=upgrade</c> with rollback <c>kept</c>, and the caller attaches to it and asks. Only when
    /// the previous install cannot be put back is the daemon stopped as before (its directory would no longer match it).
    /// </param>
    internal static string SwapScript(RemoteHostLayout layout, string token, bool useFd, string? tarWord, string? liveUpgrade = null,
        bool liveOnly = false)
    {
        liveOnly = liveOnly && liveUpgrade is not null;
        var marker = MarkerFileName(useFd);
        var removeTar = tarWord is null
            ? string.Empty
            : $"rm -f {tarWord} 2>/dev/null || echo \"{WarnMarker}could not remove the upload\"; ";
        var stop = liveUpgrade is null
            ? $"{{ {RemoteConnectionBase.KillDaemonByPidFileScript}; }}; "
            // A daemon that answers is upgraded after the swap; one that does not is stopped as before.
            : "_LU=; _UPG=; _OLDPID=" + RemoteConnectionBase.ReadPidFile + "; " +
              "if [ -n \"$_OLDPID\" ] && [ -S \"$SOCK\" ] && kill -0 \"$_OLDPID\" 2>/dev/null; then _LU=1; " +
              $"else {{ {RemoteConnectionBase.KillDaemonByPidFileScript}; }}; fi; ";
        var upgrade = liveUpgrade is null
            ? string.Empty
            : "if [ \"$_DS\" = installed ] && [ \"$_LU\" = 1 ]; then " +
              $"_UP=$(cd ~ && {liveUpgrade} </dev/null 2>/dev/null); " +
              $"case \"$_UP\" in *'{LiveUpgradeOkMarker}'*) _UPG=1; " +
              // The donor exits after it replies; its files (in the previous install) go once it has.
              $"_PID=$_OLDPID; {RemoteConnectionBase.AwaitPidExitScript};; " +
              (liveOnly
                  // Live only: put the previous install back under the daemon, which keeps serving; say why.
                  ? "*) _UPR=$(printf '%s' \"$_UP\" | tr -d '\\n' | cut -c1-300); " +
                    "if [ -e \"$_BK\" ] && rm -rf \"$_ST\" 2>/dev/null && mv \"$_D\" \"$_ST\" 2>/dev/null && mv \"$_BK\" \"$_D\" 2>/dev/null; then " +
                    // The logs went across with the swap: they come back with the install they belong to.
                    MoveLogsScript("$_ST", "$_D") +
                    "_DS=kept; _LIVEKEPT=1; _FS=upgrade; _F=\"live upgrade refused; the running server was kept: $_UPR\"; " +
                    $"else echo \"{WarnMarker}live upgrade did not happen and the previous install could not be put back; restarting the server instead: $_UPR\"; " +
                    $"{{ {RemoteConnectionBase.KillDaemonByPidFileScript}; }}; fi;; esac; fi; "
                  : $"*) echo \"{WarnMarker}live upgrade did not happen; restarting the server instead: $(printf '%s' \"$_UP\" | tr -d '\\n' | cut -c1-300)\"; " +
                    $"{{ {RemoteConnectionBase.KillDaemonByPidFileScript}; }};; esac; fi; ");
        return
            $"{{ {PathsScript(layout, token)}; _DS=broken; _F=; _FS=swap; _LIVEKEPT=; " +
            $"if [ ! -f \"$_ST/{marker}\" ]; then _F='the staged install is missing'; " +
            "[ -e \"$_D\" ] && _DS=kept; fi; " +
            "if [ -z \"$_F\" ]; then " +
            stop +
            "rm -rf \"$_BK\" 2>/dev/null; " +
            "if [ -e \"$_D\" ] && ! mv \"$_D\" \"$_BK\" 2>/dev/null; then " +
            "_F='the current install could not be moved aside'; _DS=kept; " +
            "elif ! mv \"$_ST\" \"$_D\" 2>/dev/null; then " +
            "_F='the staged install could not be moved into place'; " +
            "if [ -e \"$_BK\" ] && [ ! -e \"$_D\" ] && mv \"$_BK\" \"$_D\" 2>/dev/null; then _DS=kept; fi; " +
            // The daemon logs into its install directory, and its log is the evidence for whatever the
            // redeploy was answering, so it moves across rather than going with the old payload. NOW,
            // before anything starts on the new install: a live upgrade's new daemon opens
            // `server.log` in `$_D` as it starts, and a move made after it (as this was) renamed the
            // old log over the file the new daemon held — the old text survived, and every line the
            // running daemon wrote from then on went into a deleted file. Moved first, the donor keeps
            // writing to the same file under its new name and the new daemon appends to it.
            "else _DS=installed; " + MoveLogsScript("$_BK", "$_D") + "fi; " +
            "fi; " +
            upgrade +
            "if [ \"$_DS\" = installed ]; then " +
            // The logs moved across at the swap; never again here — a daemon may hold them open by now.
            "if [ -d \"$_BK\" ]; then " +
            $"rm -rf \"$_BK\" 2>/dev/null || echo \"{WarnMarker}could not remove the previous install\"; fi; " +
            removeTar +
            $"echo '{Marker}INSTALLED'; " +
            "else " +
            $"echo \"{FailedMarker}$_FS $_F\"; echo \"{RollbackMarker}$_DS\"; " +
            $"rm -rf \"$_ST\" 2>/dev/null || echo \"{WarnMarker}could not remove the staging directory\"; " +
            removeTar +
            "fi; " +
            (liveUpgrade is null ? string.Empty : $"if [ \"$_UPG\" = 1 ]; then echo '{Marker}UPGRADED'; fi; ") +
            "}";
    }

    /// <summary>
    /// Shell: move the daemon's logs (<c>*.log</c> and every numbered backup, <c>*.log.1</c> … — ServerLog keeps
    /// several) from one install directory into another,
    /// never over a log already there — the target's own is the one a running daemon may hold open.
    /// Both arguments are shell words (<c>"$_BK"</c>).
    /// </summary>
    internal static string MoveLogsScript(string from, string to) =>
        $"if [ -d \"{from}\" ]; then for _LG in \"{from}\"/*.log \"{from}\"/*.log.[0-9]*; do " +
        $"[ -f \"$_LG\" ] || continue; [ -e \"{to}/${{_LG##*/}}\" ] || mv \"$_LG\" \"{to}\"/ 2>/dev/null; done; fi; ";

    /// <summary>The line the new build's <c>--upgrade-daemon</c> prints when the terminals moved (LiveUpgradeClient.OkMarker).</summary>
    internal const string LiveUpgradeOkMarker = "BEAGLE_UPGRADE=OK";

    /// <summary>
    /// The installed (new) server's <c>--upgrade-daemon</c>, as shell for <see cref="SwapScript"/>: the
    /// flavor's command for the file in <c>$_D</c>, under this instance (<see cref="RemoteHostLayout.WithInstance"/>)
    /// so it reaches the instance's socket. <paramref name="dotnetWord"/> is the FD flavor's <c>dotnet</c> (a shell word).
    /// </summary>
    internal static string LiveUpgradeCommand(RemoteHostLayout layout, bool useFd, string? dotnetWord) =>
        layout.WithInstance(useFd
            ? $"{dotnetWord ?? "dotnet"} \"$_D/{ServerDllName}\""
            : $"\"$_D/{ServerBinaryName}\"") + " --upgrade-daemon";

    /// <summary>
    /// True (shell) when <c>$_D</c> holds an install of this flavor that a daemon start can run:
    /// its marker and its server file. The start-the-previous-server fallbacks are gated on it, so
    /// a failed flavor switch never starts the other flavor's payload with this flavor's command.
    /// </summary>
    internal static string StartableInstallTest(bool useFd) =>
        $"[ -f \"$_D/{MarkerFileName(useFd)}\" ] && [ -f \"$_D/{ServerFileName(useFd)}\" ]";

    /// <summary>
    /// After a failed upgrade that never stopped anything: attach to the daemon still serving (its
    /// socket is up: print <see cref="RemoteConnectionBase.DaemonStartedMarker"/>), else start the
    /// previous install if one of this flavor is there, else report there is none. Requires the
    /// socket prologue.
    /// </summary>
    internal static string StartPreviousScript(RemoteHostLayout layout, bool useFd, string startScript) =>
        $"_D=\"$HOME/{layout.ServerDirName}\"; " +
        $"if [ -S \"$SOCK\" ]; then echo {RemoteConnectionBase.DaemonStartedMarker}; " +
        $"elif {StartableInstallTest(useFd)}; then {{ {RemoteConnectionBase.KillDaemonByPidFileScript}; }}; {startScript}; " +
        $"else echo '{RemoteConnectionBase.DaemonStartFailedMarker}no previous session server is installed'; fi";

    // ---- report ------------------------------------------------------------------------------

    /// <summary>What a staged-deploy script reported.</summary>
    internal sealed record Report(
        string? Progress, string? FailedStage, string? FailedDetail, string? Rollback,
        long? NeedKb, long? FreeKb, string? Path, IReadOnlyList<string> Warnings,
        HostSetupProblem? Setup = null)
    {
        public bool Failed => FailedStage is not null;
        public bool Staged => Progress == "STAGED";
        public bool Installed => Progress is "INSTALLED" or "UPGRADED";

        /// <summary>A live-only swap whose daemon refused the handover: the previous install is back and the daemon still serves.</summary>
        public bool LiveUpgradeRefused => FailedStage == "upgrade";

        /// <summary>The running daemon handed its terminals to the new build instead of being stopped.</summary>
        public bool Upgraded => Progress == "UPGRADED";
        public bool SpaceOk => Progress == "SPACE_OK";

        /// <summary>
        /// The phrase for a user-facing message: fixed text per stage, plus the numbers and the
        /// host path for a space failure (checked: absolute, printable, bounded). Never tar's or
        /// the server's own output, which stays in <see cref="FailedDetail"/> for the log.
        /// </summary>
        public string UserPhrase()
        {
            switch (FailedStage)
            {
                case "space":
                    var need = ((NeedKb ?? 0) + 1023) / 1024;
                    var free = (FreeKb ?? 0) / 1024;
                    var where = Path is { Length: > 0 and <= 300 } p && p.StartsWith('/') && !p.Any(char.IsControl)
                        ? $" in {p}" : string.Empty;
                    return $"not enough disk space on the host to stage the upgrade: {need} MB needed{where}, " +
                           $"{free} MB free (short by {Math.Max(1, need - free)} MB)";
                case "upload": return "the session server payload did not arrive intact on the host";
                case "extract": return "the session server payload could not be unpacked on the host";
                case not null when Setup is { } setup:
                    return setup.Kind == HostSetupKind.DiskFull
                        ? setup.Reason
                        : $"the host needs setup: {setup.Reason}" + (setup.Command is { } c ? $"; run there: {c}" : "");
                case "verify": return "the unpacked session server failed its check on the host";
                case "swap": return "the new session server could not be moved into place on the host";
                case "upgrade": return "the session server could not be upgraded live, so it was kept running";
                default: return "the session server upgrade failed on the host";
            }
        }
    }

    /// <summary>Reads the <c>BEAGLE_DEPLOY*</c> lines of a script's output; the last of each wins.</summary>
    internal static Report Parse(string? output)
    {
        string? progress = null, stage = null, detail = null, rollback = null, path = null;
        long? need = null, free = null;
        var warnings = new List<string>();
        var printed = new List<string>();
        var os = new List<string>();

        foreach (var raw in (output ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(FailedMarker, StringComparison.Ordinal))
            {
                var body = line[FailedMarker.Length..];
                var sp = body.IndexOf(' ');
                stage = sp < 0 ? body : body[..sp];
                detail = sp < 0 ? string.Empty : body[(sp + 1)..];
                if (stage == "space")
                {
                    need = ReadLong(detail, "need_kb=");
                    free = ReadLong(detail, "free_kb=");
                    var at = detail.IndexOf("path=", StringComparison.Ordinal);
                    path = at < 0 ? null : detail[(at + "path=".Length)..];
                }
            }
            else if (line.StartsWith(RollbackMarker, StringComparison.Ordinal)) rollback = line[RollbackMarker.Length..];
            else if (line.StartsWith(OutputMarker, StringComparison.Ordinal)) printed.Add(line[OutputMarker.Length..]);
            else if (line.StartsWith(OsMarker, StringComparison.Ordinal)) os.Add(line[OsMarker.Length..]);
            else if (line.StartsWith(WarnMarker, StringComparison.Ordinal)) warnings.Add(line[WarnMarker.Length..]);
            else if (line.StartsWith(Marker, StringComparison.Ordinal)) progress = line[Marker.Length..];
        }

        HostSetupProblem? setup = null;
        if (stage == "space")
            setup = HostSetup.DiskFull(new Report(progress, stage, detail, rollback, need, free, path, warnings).UserPhrase());
        if (stage == "verify" && printed.Count > 0)
        {
            var text = string.Join('\n', printed);
            detail = $"{detail}: {text}";
            setup = HostSetup.Diagnose(text, HostOs.Parse(os));
        }

        return new Report(progress, stage, detail, rollback, need, free, path, warnings, setup);

        static long? ReadLong(string text, string key)
        {
            var at = text.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) return null;
            var start = at + key.Length;
            var end = start;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            return long.TryParse(text.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out var v)
                ? v : null;
        }
    }

    // ---- local temp payloads -----------------------------------------------------------------

    /// <summary>
    /// Removes payload tars a GUI built in the local temp directory (the dev-tree fallback) and
    /// never got to delete — a crash or a kill between building and the <c>finally</c>. Only the
    /// given prefix, only older than <see cref="StaleMinutes"/>, so a concurrent connect's tar is
    /// never taken. Failures are logged, never thrown.
    /// </summary>
    internal static void SweepLocalTempTars(string prefix, Action<string> log, string? directory = null)
    {
        try
        {
            var dir = directory ?? System.IO.Path.GetTempPath();
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(StaleMinutes);
            foreach (var file in Directory.EnumerateFiles(dir, prefix + "*.tar.gz"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch (Exception ex) { log($"could not remove a stale deploy payload {System.IO.Path.GetFileName(file)}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { log($"could not sweep stale deploy payloads: {ex.Message}"); }
    }
}
