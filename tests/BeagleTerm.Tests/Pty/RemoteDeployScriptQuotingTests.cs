using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The deploy scripts interpolate host-derived paths into shell strings. They used to do it raw
/// (<c>wslpath '{tarPath}'</c>, <c>cd {remoteDir}</c>), so an apostrophe in a Windows user name or
/// temp directory ended the quoting early; and they were split by <c>;</c>, so a failed
/// <c>wslpath</c> went on to <c>rm -rf ~/.beagle-term</c> and a failed extraction still wrote the
/// NEW version marker over the old install.
/// </summary>
public class RemoteDeployScriptQuotingTests
{
    private const string ApostrophePath = @"C:\Users\O'Brien\AppData\Local\Temp\beagle deploy.tar.gz";

    [Fact]
    public void WslExtract_QuotesATarPathWithAnApostrophe()
    {
        var script = WslConnection.BuildExtractScript(ApostrophePath, "abc123", "~/.beagle-term/.version");

        Assert.Contains(@"wslpath 'C:/Users/O'\''Brien/AppData/Local/Temp/beagle deploy.tar.gz'", script);
        Assert.DoesNotContain("'C:/Users/O'Brien", script);
    }

    [Fact]
    public void WslExtract_NeverWipesTheInstallUnlessTheTranslationSucceeded()
    {
        var script = WslConnection.BuildExtractScript(ApostrophePath, "abc123", "~/.beagle-term/.version");

        var wslpath = script.IndexOf("wslpath", StringComparison.Ordinal);
        var rm = script.IndexOf("rm -rf", StringComparison.Ordinal);
        Assert.True(wslpath >= 0 && rm > wslpath);
        // Everything from the translation to the rm is &&-joined: no ';' can restart the chain.
        Assert.DoesNotContain(";", script[wslpath..rm]);
        Assert.Contains("exit 1", script);
    }

    [Fact]
    public void WslExtract_ClearsTheInstall_ButKeepsTheDaemonsLogs()
    {
        // The daemon logs into its install directory (ServerLog / RemoteHostLayout.ServerLogPath);
        // a whole-directory rm -rf took the log of the daemon the redeploy was replacing.
        var script = WslConnection.BuildExtractScript("C:/x.tar.gz", "abc123", "~/.beagle-term/.version");

        Assert.DoesNotContain("rm -rf ~/.beagle-term", script);
        Assert.Contains("find ~/.beagle-term -mindepth 1 -maxdepth 1 ! -name '*.log' ! -name '*.log.1' -exec rm -rf {} +", script);
    }

    [Fact]
    public void WslExtract_WritesTheVersionMarkerLast_AndOnlyOnSuccess()
    {
        var script = WslConnection.BuildExtractScript("C:/x.tar.gz", "abc123", "~/.beagle-term/.version");

        var marker = script.IndexOf("echo 'abc123' > ~/.beagle-term/.version", StringComparison.Ordinal);
        Assert.True(marker > 0);
        // No '|| true' left in the chain before the marker to swallow an extraction failure.
        Assert.DoesNotContain("|| true", script[..marker]);
    }

    [Fact]
    public void SshExtract_QuotesAHomeDirectoryWithAnApostropheAndASpace()
    {
        var script = WorkspaceConnection.BuildExtractScript(
            "/home/o'brien x/.beagle-term", ".workspace-server-deploy.tar.gz", "abc123",
            "/home/o'brien x/.beagle-term/.version");

        Assert.Contains(@"cd '/home/o'\''brien x/.beagle-term' &&", script);
        Assert.Contains(@"> '/home/o'\''brien x/.beagle-term/.version.tmp' && mv -f '/home/o'\''brien x/.beagle-term/.version.tmp' '/home/o'\''brien x/.beagle-term/.version'", script);
        Assert.Contains("exit 1", script);
    }

    [Fact]
    public void Extract_ReplacesTheMarkerByRename_NotInPlace()
    {
        // In place (`echo > .version`) fails on a marker the deploying user cannot write — and now
        // that a failed step fails the deploy, that turned a stray root-owned marker into a host
        // that could never be redeployed. A rename needs only the directory to be writable.
        var wsl = WslConnection.BuildExtractScript("C:/x.tar.gz", "abc123", "~/.beagle-term/.version");
        Assert.Contains("echo 'abc123' > ~/.beagle-term/.version.tmp && mv -f ~/.beagle-term/.version.tmp ~/.beagle-term/.version", wsl);

        var ssh = WorkspaceConnection.BuildExtractScript(
            "/home/u/.beagle-term", "p.tar.gz", "abc123", "/home/u/.beagle-term/.version-fd");
        Assert.Contains("> '/home/u/.beagle-term/.version-fd.tmp' && mv -f '/home/u/.beagle-term/.version-fd.tmp' '/home/u/.beagle-term/.version-fd'", ssh);
    }

    [Fact]
    public void DaemonLog_IsScopedByUserAndInstance()
    {
        var dev = WslConnection.DaemonLogPathFor("default");
        var e2e = WslConnection.DaemonLogPathFor("e2e");

        Assert.NotEqual(dev, e2e);
        Assert.Contains("$(id -u)", dev);
        Assert.EndsWith("-e2e.log", e2e);
        // Normalised, so it is safe inside the double quotes every use site wraps it in.
        // The `$(id -u)` substitution legitimately contains a space; the instance-derived tail
        // after it must not.
        var hostile = WslConnection.DaemonLogPathFor("a\"b; rm -rf /");
        var instanceTail = hostile[(hostile.IndexOf("$(id -u)", StringComparison.Ordinal) + "$(id -u)".Length)..];
        Assert.DoesNotContain("\"", hostile);
        Assert.DoesNotContain(" ", instanceTail);
        Assert.DoesNotContain(";", instanceTail);
        Assert.DoesNotContain("/", instanceTail);
    }

    /// <summary>
    /// End to end through a real POSIX shell when one is on PATH (Linux tier, or Git Bash on
    /// Windows): the quoted form must reach the program as ONE argument, apostrophe intact.
    /// </summary>
    [Fact]
    public void PosixShellQuote_RoundTripsAnApostropheThroughARealShell()
    {
        var sh = FindShell();
        if (sh is null) return; // string-level tests above carry the assertion on hosts without sh

        var value = "O'Brien x/$(echo pwned)`id`";
        var psi = new ProcessStartInfo(sh)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"printf '%s' {PosixShell.Quote(value)}");

        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);

        Assert.Equal(value, output);
    }

    private static string? FindShell()
    {
        foreach (var candidate in new[] { "/bin/sh", @"C:\Program Files\Git\bin\sh.exe" })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    [Fact]
    public void SshExtract_ClearsTheOldPayloadAndBothMarkers_BeforeUnpacking()
    {
        var script = WorkspaceConnection.BuildExtractScript(
            "/home/u/.beagle-term", ".workspace-server-deploy.tar.gz", "abc123", "/home/u/.beagle-term/.version");

        var clear = script.IndexOf("find . -mindepth 1 -maxdepth 1", StringComparison.Ordinal);
        var unpack = script.IndexOf("tar xzf", StringComparison.Ordinal);
        Assert.True(clear > 0 && unpack > clear, script);
        // The clear spares logs (and the rotated backup) and the upload it is about to unpack, and nothing else.
        Assert.Contains("! -name '*.log' ! -name '*.log.1' ! -name '.workspace-server-deploy*' -exec rm -rf {} +", script[clear..unpack]);
        Assert.DoesNotContain(";", script[clear..unpack]);
    }

    /// <summary>
    /// The flavor flip, run for real: an SC deploy over an FD install must not leave the FD
    /// marker behind. It did, and when dotnet came back the FD marker matched, nothing was
    /// redeployed, and the daemon could never start ("Could not resolve CoreCLR path").
    /// </summary>
    [SkippableFact]
    public async Task SshExtract_AnScDeployOverAnFdInstall_LeavesNoFdMarker_InARealShell()
    {
        var sh = FindPosixShWithCoreutils();
        Skip.If(sh is null, "no POSIX sh with find/tar on this machine");
        var root = Directory.CreateTempSubdirectory("beagle-extract-").FullName;
        try
        {
            var dir = Path.Combine(root, ".beagle-term");
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, ".version-fd"), "fd-hash");
            await File.WriteAllTextAsync(Path.Combine(dir, "BeagleTerm.SessionServer.deps.json"), "{\"fd\":true}");
            await File.WriteAllTextAsync(Path.Combine(dir, "Stale.Module.dll"), "old");
            await File.WriteAllTextAsync(Path.Combine(dir, "server.log"), "keep me");

            var payload = Path.Combine(root, "payload");
            Directory.CreateDirectory(payload);
            await File.WriteAllTextAsync(Path.Combine(payload, "BeagleTerm.SessionServer"), "apphost");
            await File.WriteAllTextAsync(Path.Combine(payload, "BeagleTerm.SessionServer.deps.json"), "{\"sc\":true}");
            const string tarName = ".workspace-server-deploy.tok.tar.gz";
            await using (var file = File.Create(Path.Combine(dir, tarName)))
            await using (var gz = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest))
                await System.Formats.Tar.TarFile.CreateFromDirectoryAsync(payload, gz, includeBaseDirectory: false);

            var posixDir = dir.Replace('\\', '/');
            var script = WorkspaceConnection.BuildExtractScript(posixDir, tarName, "sc-hash", posixDir + "/.version");
            var (exit, stderr) = RunScript(sh!, script);

            Assert.True(exit == 0, stderr);
            Assert.Equal("sc-hash", (await File.ReadAllTextAsync(Path.Combine(dir, ".version"))).Trim());
            Assert.False(File.Exists(Path.Combine(dir, ".version-fd")));
            Assert.False(File.Exists(Path.Combine(dir, "Stale.Module.dll")));
            Assert.Equal("{\"sc\":true}", await File.ReadAllTextAsync(Path.Combine(dir, "BeagleTerm.SessionServer.deps.json")));
            Assert.True(File.Exists(Path.Combine(dir, "workspace-server")));
            Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(dir, "server.log")));
            Assert.False(File.Exists(Path.Combine(dir, tarName)));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void WslDeploy_RecordsItsDeployerBeforeItWrites_AndClearsTheRecordAfter()
    {
        // A cancelled WSL connect kills wsl.exe on the Windows side only; the sh -c inside the
        // distro went on extracting after the lock was released. SSH records its group so the
        // release can end it — WSL now does the same, at the same points.
        var script = WslConnection.BuildDeployScript(@"C:\t\payload.tar.gz", "abc", "~/.beagle-term/.version");

        var record = script.IndexOf(RemoteConnectionBase.RecordDeployerScript, StringComparison.Ordinal);
        var kill = script.IndexOf(RemoteConnectionBase.KillDaemonByPidFileScript, StringComparison.Ordinal);
        var extract = script.IndexOf("find ~/.beagle-term ", StringComparison.Ordinal);
        var clear = script.IndexOf(RemoteConnectionBase.ClearDeployerScript, StringComparison.Ordinal);
        Assert.True(record >= 0 && record < kill && kill < extract && extract < clear, script);
        Assert.EndsWith(RemoteConnectionBase.ClearDeployerScript, script);
        Assert.DoesNotContain("pkill", script); // a pattern kill here would match this very shell
    }

    [Fact]
    public void WslOrphanKill_UsesTheBracketForm_SoItCannotMatchItsOwnShell()
    {
        // Bracketed AND scoped to this instance's install directory (RemoteHostLayoutTests covers
        // the cross-instance and own-shell matching).
        using var _ = RemoteHostLayout.UseForTest(null);
        Assert.Contains("'[.]beagle-term/BeagleTerm[.]SessionServer[.]dll --daemon'", WslConnection.KillOrphanDaemonsScript);
        Assert.Contains("'[.]beagle-term/workspace-server --daemon'", WslConnection.KillOrphanDaemonsScript);
    }

    /// <summary>A POSIX sh whose PATH reaches find/tar/gzip (Git's usr/bin on Windows).</summary>
    private static string? FindPosixShWithCoreutils()
    {
        if (!OperatingSystem.IsWindows()) return File.Exists("/bin/sh") ? "/bin/sh" : null;
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            var candidate = Path.Combine(root, "Git", "usr", "bin", "sh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static (int Exit, string Stderr) RunScript(string sh, string script)
    {
        var psi = new ProcessStartInfo(sh)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        // The child's own environment, never this process's (.claude/rules/test-hygiene R1).
        psi.Environment["PATH"] = Path.GetDirectoryName(sh) + Path.PathSeparator
            + Environment.GetEnvironmentVariable("PATH");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000), "the extract script did not finish");
        return (p.ExitCode, stderr.GetAwaiter().GetResult() + stdout.GetAwaiter().GetResult());
    }
}
