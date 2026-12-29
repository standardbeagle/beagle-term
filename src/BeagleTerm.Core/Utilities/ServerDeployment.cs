using System.Globalization;

namespace BeagleTerm.Utilities;

/// <summary>A host's mark that it keeps an early build for now: which build (its version hash) and until when, by the host's clock.</summary>
public sealed record EarlyBuildMark(string Build, DateTimeOffset Until);

/// <summary>
/// Locates embedded session-server binaries for remote deployment.
/// Used by WorkspaceConnection (SSH) and WslConnection to find the bundled server.
/// </summary>
public static class ServerDeployment
{
    /// <summary>
    /// Finds the embedded session server for the given runtime identifier:
    /// <c>{AppDir}/session-server/{rid}</c> (self-contained) or <c>{AppDir}/session-server/{rid}-fd</c>
    /// (framework-dependent). A package carries it packed, as <c>.tar.gz</c>, <c>.hash</c> and <c>.list</c>
    /// beside that path, and the folder itself is not there; a developer build has the folder.
    /// What is in it: <see cref="EmbeddedServerFiles"/>.
    /// </summary>
    /// <param name="rid">Target runtime identifier (e.g. "linux-x64", "linux-arm64").</param>
    /// <param name="frameworkDependent">
    /// When true, looks for the smaller framework-dependent build variant ({rid}-fd).
    /// The caller must confirm the remote host has a compatible .NET runtime before using this.
    /// </param>
    /// <returns>The path if the server is there, packed or as a folder, or null.</returns>
    public static string? FindEmbeddedServerDir(string rid, bool frameworkDependent = false)
    {
        var dirName = frameworkDependent ? $"{rid}-fd" : rid;
        var candidate = Path.Combine(AppContext.BaseDirectory, "session-server", dirName);

        var packed = File.Exists(candidate + ".tar.gz") && File.Exists(candidate + ".hash") && File.Exists(candidate + ListExtension);
        return packed || File.Exists(Path.Combine(candidate, "BeagleTerm.SessionServer")) ? candidate : null;
    }

    private const string ListExtension = ".list";

    /// <summary>
    /// The files of an embedded server (<see cref="FindEmbeddedServerDir"/>) with their sizes: from the list beside its
    /// archive, or from the folder of a developer build. The files the version hash covers, in its order.
    /// </summary>
    public static IReadOnlyList<(string Relative, long Size)> EmbeddedServerFiles(string embeddedDir)
    {
        var list = embeddedDir + ListExtension;
        if (File.Exists(list))
        {
            return File.ReadLines(list).Select(line => line.Split('\t', 2))
                .Select(f => (f[1], long.Parse(f[0], NumberStyles.None, CultureInfo.InvariantCulture))).ToList();
        }
        return ServerVersionHash.EnumerateManifestFiles(embeddedDir)
            .Select(f => (f.Relative, new FileInfo(f.Full).Length)).ToList();
    }

    /// <summary>
    /// The text of the <c>.list</c> that a package carries beside a server's archive: <c>{size}\t{relative/path}\n</c> for
    /// each file of <paramref name="directory"/>. Written by the session server's <c>--list-dir</c>, read by
    /// <see cref="EmbeddedServerFiles"/>, compared with the archive by <c>scripts/verify-package.ps1</c>.
    /// </summary>
    public static string ListDirectory(string directory) =>
        string.Concat(ServerVersionHash.EnumerateManifestFiles(directory)
            .Select(f => string.Create(CultureInfo.InvariantCulture, $"{new FileInfo(f.Full).Length}\t{f.Relative}\n")));

    /// <summary>
    /// Finds the pre-built tar.gz for the given runtime identifier.
    /// Created by build.sh at <c>{AppDir}/session-server/{rid}[-fd].tar.gz</c>.
    /// Returns null if the file doesn't exist (e.g. dev mode without a full build).
    /// </summary>
    public static string? FindEmbeddedServerTar(string rid, bool frameworkDependent = false)
    {
        var name = frameworkDependent ? $"{rid}-fd" : rid;
        var candidate = Path.Combine(AppContext.BaseDirectory, "session-server", $"{name}.tar.gz");
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Reads the pre-computed SHA256 hash for the given runtime identifier.
    /// Created by build.sh at <c>{AppDir}/session-server/{rid}[-fd].hash</c>.
    /// Returns null if the file doesn't exist (e.g. dev mode without a full build).
    /// </summary>
    public static string? ReadEmbeddedVersionHash(string rid, bool frameworkDependent = false)
    {
        var name = frameworkDependent ? $"{rid}-fd" : rid;
        var candidate = Path.Combine(AppContext.BaseDirectory, "session-server", $"{name}.hash");
        if (!File.Exists(candidate)) return null;
        return File.ReadAllText(candidate).Trim();
    }

    /// <summary>
    /// Returns true if the probed .NET runtime list can run the framework-dependent session server.
    /// The server targets net10.0 and the default roll-forward policy stays within major 10, so
    /// only a 10.x runtime qualifies: 11.x does NOT (an SDK or runtime of a later major is a
    /// different framework, not a newer compatible one). Input is the probe's comma-separated
    /// runtime list (see <c>RemoteConnectionBase.RemoteDotnetProbeScript</c>); a single version
    /// ("10.0.100+build") is a list of one. A prerelease of 10.0.0 sorts BEFORE the 10.0.0 the
    /// runtimeconfig requests and does not satisfy it. "MISSING" or unparseable output is false.
    /// </summary>
    public static bool IsDotNetCompatible(string versionOutput)
    {
        if (string.IsNullOrWhiteSpace(versionOutput)) return false;
        foreach (var candidate in versionOutput.Split(','))
        {
            var text = candidate.Trim();
            if (text.Length == 0 || text == "MISSING") continue;
            var isPrerelease = text.Contains('-', StringComparison.Ordinal);
            var clean = text.Split(['+', '-', ' '])[0];
            if (!Version.TryParse(clean, out var v) || v.Major != 10) continue;
            if (isPrerelease && v.Minor == 0 && Math.Max(v.Build, 0) == 0) continue;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Single judge of the FD-vs-SC deployment path (see .claude/rules/deployment-topology.md).
    /// Prefers the smaller framework-dependent layout when the remote runtime can run it
    /// (<see cref="IsDotNetCompatible"/>) <em>and</em> that layout was actually shipped;
    /// otherwise falls back to the self-contained layout.
    /// </summary>
    /// <param name="rid">Target runtime identifier (e.g. "linux-x64").</param>
    /// <param name="dotnetVersionOutput">Raw <c>dotnet --version</c> output from the remote host
    /// ("MISSING" when absent).</param>
    /// <returns>The path of the chosen embedded server (null when nothing is embedded for
    /// <paramref name="rid"/>) and whether it is the framework-dependent variant.</returns>
    public static (string? Dir, bool UseFd) SelectEmbeddedServer(string rid, string dotnetVersionOutput)
    {
        var fdDir = IsDotNetCompatible(dotnetVersionOutput)
            ? FindEmbeddedServerDir(rid, frameworkDependent: true)
            : null;

        return fdDir is not null
            ? (fdDir, true)
            : (FindEmbeddedServerDir(rid), false);
    }

    /// <summary>
    /// Single judge of the local version hash a remote <c>.version</c>/<c>.version-fd</c> file is
    /// compared against: build.sh's pre-built <c>.hash</c> sidecar wins, with a runtime recompute
    /// only as a dev-mode fallback. Both the connect path and the doctor must use this, otherwise
    /// a stale <c>.hash</c> makes them disagree about whether a redeploy is needed.
    /// </summary>
    public static string? ResolveLocalVersionHash(string rid, bool frameworkDependent)
        => ReadEmbeddedVersionHash(rid, frameworkDependent)
           ?? ComputeHashFallback(rid, frameworkDependent);

    /// <summary>
    /// Dev mode fallback: creates a .tar.gz of a directory when no pre-built tar exists.
    /// </summary>
    public static async Task CreateTarGzAsync(string sourceDir, string outputPath, CancellationToken ct)
    {
        using var process = new System.Diagnostics.Process();
        process.StartInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = LaunchDirectory.Program("tar"),
            WorkingDirectory = LaunchDirectory.ForChildren(),
            ArgumentList = { "czf", Path.GetFullPath(outputPath), "-C", Path.GetFullPath(sourceDir), "." },
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        process.Start();

        // Drain stderr CONCURRENTLY. Reading it only after WaitForExitAsync deadlocks as soon as
        // tar writes more than the pipe buffer (a long list of "file changed as we read it"
        // warnings): tar blocks on the full pipe, and we block waiting for tar to exit.
        // Not tied to ct — it ends when tar's stderr closes, which the kill below guarantees.
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // A cancelled connect must not leave tar running (and writing outputPath) behind it.
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* already exited */ }
            catch (System.ComponentModel.Win32Exception) { /* exiting; nothing left to kill */ }
            try { await stderrTask.ConfigureAwait(false); } catch { /* cancellation wins */ }
            throw;
        }

        var stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Failed to create deploy tarball: {stderr}");
        }
    }

    /// <summary>
    /// Computes a version hash at runtime when no pre-built .hash file exists.
    /// Hashes the whole payload, matching what <c>scripts/build.sh</c> writes into the sidecar —
    /// see <see cref="ServerVersionHash.ComputeDirectory"/> for why one DLL was not enough.
    /// Memoized per payload (<see cref="ServerVersionHash.ComputeDirectoryMemoized"/>): every
    /// connect and every doctor run lands here when no sidecar was shipped, and re-reading
    /// 60-140 MB each time bought nothing while the payload had not changed.
    /// </summary>
    public static string? ComputeHashFallback(string rid, bool fd)
    {
        var dir = FindEmbeddedServerDir(rid, fd);
        return dir is null ? null : ServerVersionHash.ComputeDirectoryMemoized(dir);
    }

    /// <summary>Whether the host serves the very build it is marked to keep for now (<see cref="EarlyBuildMark"/>).</summary>
    public static bool KeepsEarlyBuild(string? remoteHash, bool socketRunning, EarlyBuildMark? mark)
        => socketRunning && remoteHash is not null && mark?.Build == remoteHash;

    /// <summary>
    /// Whether a connect must redeploy the payload, and whether it must (re)start the daemon.
    ///
    /// <para>
    /// Both transports asked this question with the same three lines copied into each. That is
    /// the duplication <c>.claude/rules/single-source-of-truth.md</c> is about, and it is
    /// load-bearing here: this decision is the entire remote-upgrade mechanism, and a fix
    /// applied to one copy would leave the other host type running stale servers.
    /// </para>
    /// </summary>
    /// <param name="embeddedDir">Path of the chosen payload, or null when nothing is embedded.</param>
    /// <param name="localHash">Hash of that payload, or null when it could not be computed.</param>
    /// <param name="remoteHash">Hash the remote recorded at its last deploy, or null when none.</param>
    /// <param name="socketRunning">Whether the remote daemon's socket is currently live.</param>
    /// <param name="daemonProcessAlive">
    /// Whether a session-server PROCESS is alive on the host, which is not the same question as
    /// whether its socket is bound. A daemon whose socket was removed underneath it — a /tmp
    /// cleaner, an over-eager cleanup — is unreachable but still holds every PTY session and agent
    /// chat it was serving. The bootstrap probe used to resolve that by killing it on sight, before
    /// any decision was made and therefore before any confirmation could apply. It is reported
    /// instead, and lands here: unreachable does not make the kill free, so this counts toward
    /// <see cref="DeploymentDecision.ReplacesRunningServer"/> and the kill goes through the
    /// confirmer like every other one.
    /// </param>
    /// <param name="earlyBuild">
    /// The build the host is marked to keep for now (<c>RemoteConnectionBase.EarlyBuildProbeScript</c>), or null.
    /// It holds only while that very build is installed AND serving. A marked server that is down is deployed over
    /// like any other: an early build that does not start or that crashed must never keep a host unreachable.
    /// </param>
    public static DeploymentDecision Evaluate(
        string? embeddedDir, string? localHash, string? remoteHash, bool socketRunning,
        bool daemonProcessAlive = false, EarlyBuildMark? earlyBuild = null)
    {
        // Never redeploy on a null local hash: "cannot tell" is not "is stale". Doing so would
        // reinstall on every connect for any build that failed to produce a hash.
        var needsDeploy = embeddedDir is not null
            && localHash is not null
            && remoteHash != localHash
            && !KeepsEarlyBuild(remoteHash, socketRunning, earlyBuild);

        // A redeploy replaces the binary the running daemon was started from, so the daemon has
        // to come back on the new one. Deploying without restarting is the failure that looks
        // like a successful upgrade: new files on disk, old code still serving.
        var needsDaemonStart = !socketRunning || needsDeploy;

        return new DeploymentDecision(
            needsDeploy,
            needsDaemonStart,
            // The destructive case, called out separately because it is the only one that costs
            // the user something they cannot get back. Everything the daemon holds is in its
            // memory — live PTY sessions, running agent chats — and restarting it ends all of
            // them. A daemon that is merely DOWN can be replaced freely; one that is SERVING
            // cannot, and the difference is not visible from the payload hash alone.
            //
            // "Serving" is a process, not a socket. With the socket up the two coincide
            // (socketRunning implies needsDaemonStart == needsDeploy, so this reduces exactly to
            // the old `needsDeploy && socketRunning`). They come apart for a daemon whose socket
            // is gone but whose process is alive: nothing can attach to it, so a start IS needed,
            // and that start begins by killing something that is still holding the user's work.
            ReplacesRunningServer:
                (needsDeploy || needsDaemonStart) && (socketRunning || daemonProcessAlive));
    }
}

/// <summary>Outcome of <see cref="ServerDeployment.Evaluate"/>.</summary>
/// <param name="NeedsDeploy">Upload and extract the payload.</param>
/// <param name="NeedsDaemonStart">Start the daemon (it is down, or the payload just changed).</param>
/// <param name="ReplacesRunningServer">
/// The deploy will restart a daemon that is currently serving, ending everything it holds:
/// live PTY sessions and running agent chats exist only in that process's memory. Callers must
/// get the user's agreement before proceeding — this is the one outcome that destroys work.
/// </param>
public readonly record struct DeploymentDecision(
    bool NeedsDeploy, bool NeedsDaemonStart, bool ReplacesRunningServer = false)
{
    /// <summary>True when the connect can attach to what is already running, doing nothing else.</summary>
    public bool IsNoOp => !NeedsDeploy && !NeedsDaemonStart;
}
