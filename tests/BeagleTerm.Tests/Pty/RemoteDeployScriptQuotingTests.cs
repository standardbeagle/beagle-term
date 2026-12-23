using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The deploy scripts interpolate host-derived paths into shell strings. They used to do it raw
/// (<c>wslpath '{tarPath}'</c>, <c>cd {remoteDir}</c>), so an apostrophe in a Windows user name or
/// temp directory ended the quoting early; and they were split by <c>;</c>, so a failed
/// <c>wslpath</c> went on to <c>rm -rf ~/.beagle-term</c> and a failed extraction still wrote the
/// NEW version marker over the old install. The upgrade is now staged (<see cref="StagedDeploy"/>);
/// <c>StagedDeployShellTests</c> runs it for real.
/// </summary>
public class RemoteDeployScriptQuotingTests
{
    private const string ApostrophePath = @"C:\Users\O'Brien\AppData\Local\Temp\beagle deploy.tar.gz";

    [Fact]
    public void WslPrepare_QuotesATarPathWithAnApostrophe()
    {
        var script = WslConnection.BuildPrepareScript("tok", ApostrophePath, false, "abc123", 1, null);

        Assert.Contains(@"wslpath 'C:/Users/O'\''Brien/AppData/Local/Temp/beagle deploy.tar.gz'", script);
        Assert.DoesNotContain("'C:/Users/O'Brien", script);
    }

    [Fact]
    public void Prepare_NeverTouchesTheRunningInstall()
    {
        // Stage and verify happen BESIDE the install: nothing in them deletes, moves or empties it,
        // and nothing stops the daemon. A failure there costs the upgrade, never the server.
        foreach (var script in new[]
        {
            WslConnection.BuildPrepareScript("tok", ApostrophePath, false, "abc123", 1, null),
            WorkspaceConnection.BuildPrepareScript(RemoteHostLayout.For(null), "tok", "'/h/u.tar.gz'", true, "abc123", 1, "dotnet"),
        })
        {
            Assert.DoesNotContain("rm -rf \"$_D\"", script);
            Assert.DoesNotContain("mv \"$_D\"", script);
            Assert.DoesNotContain("find \"$_D\" -mindepth", script);
            Assert.DoesNotContain(RemoteConnectionBase.KillDaemonByPidFileScript, script);
            Assert.DoesNotContain("pkill", script);
            // Composed scripts report; they never end the shell before its report.
            Assert.DoesNotContain("exit 1", script);
            Assert.DoesNotContain("exit 0", script);
        }
    }

    [Fact]
    public void Prepare_WritesTheVersionMarkerIntoStaging_AfterTheVerify_ByRename()
    {
        var script = WorkspaceConnection.BuildPrepareScript(RemoteHostLayout.For(null), "tok", "'/h/u.tar.gz'",
            useFd: true, "abc123", 1, "dotnet");

        var verify = script.IndexOf("verify the payload has no BeagleTerm.SessionServer.dll", StringComparison.Ordinal);
        var marker = script.IndexOf("echo 'abc123' > \"$_ST/.version-fd.tmp\" && mv -f \"$_ST/.version-fd.tmp\" \"$_ST/.version-fd\"", StringComparison.Ordinal);
        Assert.True(verify > 0 && marker > verify, script);
        Assert.DoesNotContain("|| true", script[..marker]);
    }

    [Fact]
    public void Prepare_UnpacksIntoAnEmptyStagingDirectory()
    {
        // The other flavor's marker (and any module a stale payload had) can never survive an
        // upgrade: staging starts empty and replaces the install whole.
        var script = WorkspaceConnection.BuildPrepareScript(RemoteHostLayout.For(null), "tok", "'/h/u.tar.gz'",
            useFd: false, "abc123", 1, null);
        Assert.Contains("rm -rf \"$_ST\" && mkdir -p \"$_ST\" && tar xzf \"$_TAR\" -C \"$_ST\"", script);
    }

    [Fact]
    public void SshPrepare_QuotesAHomeDirectoryWithAnApostropheAndASpace()
    {
        var tar = PosixShell.Quote("/home/o'brien x/.beagle-term.upload-tok.tar.gz");
        var script = WorkspaceConnection.BuildPrepareScript(RemoteHostLayout.For(null), "tok", tar, true, "abc123", 1, null);

        Assert.Contains(@"_TAR='/home/o'\''brien x/.beagle-term.upload-tok.tar.gz' && [ -f ""$_TAR"" ]", script);
    }

    [Fact]
    public void Swap_StopsTheDaemonOnlyAfterStaging_AndRestoresThePreviousInstallOnFailure()
    {
        var swap = StagedDeploy.SwapScript(RemoteHostLayout.For(null), "tok", useFd: false, tarWord: null);

        var check = swap.IndexOf("if [ ! -f \"$_ST/.version\" ]", StringComparison.Ordinal);
        var kill = swap.IndexOf(RemoteConnectionBase.KillDaemonByPidFileScript, StringComparison.Ordinal);
        var aside = swap.IndexOf("mv \"$_D\" \"$_BK\"", StringComparison.Ordinal);
        var into = swap.IndexOf("mv \"$_ST\" \"$_D\"", StringComparison.Ordinal);
        var restore = swap.IndexOf("mv \"$_BK\" \"$_D\"", StringComparison.Ordinal);
        Assert.True(check >= 0 && check < kill && kill < aside && aside < into && into < restore, swap);
        // Logs (and the rotated backup) move across to the new install, at the swap: before anything
        // (a live upgrade's new daemon) can have opened a log there, never after.
        var logs = swap.IndexOf(StagedDeploy.MoveLogsScript("$_BK", "$_D"), StringComparison.Ordinal);
        Assert.True(logs > into, swap);
        var live = StagedDeploy.SwapScript(RemoteHostLayout.For(null), "tok", useFd: false, tarWord: null, liveUpgrade: "upgrade-cmd");
        Assert.True(live.IndexOf(StagedDeploy.MoveLogsScript("$_BK", "$_D"), StringComparison.Ordinal)
            < live.IndexOf("upgrade-cmd", StringComparison.Ordinal), live);
    }

    [Fact]
    public void WslSwap_RecordsItsDeployerBeforeItWrites_AndClearsTheRecordAfter()
    {
        // A cancelled WSL connect kills wsl.exe on the Windows side only; the sh -c inside the
        // distro went on writing after the lock was released. SSH records its group so the
        // release can end it — WSL does the same, at the same points.
        var script = WslConnection.BuildSwapScript("tok", false);

        var record = script.IndexOf(RemoteConnectionBase.RecordDeployerScript, StringComparison.Ordinal);
        var kill = script.IndexOf(RemoteConnectionBase.KillDaemonByPidFileScript, StringComparison.Ordinal);
        var swap = script.IndexOf("mv \"$_ST\" \"$_D\"", StringComparison.Ordinal);
        var clear = script.IndexOf(RemoteConnectionBase.ClearDeployerScript, StringComparison.Ordinal);
        Assert.True(record >= 0 && record < kill && kill < swap && swap < clear, script);
        Assert.DoesNotContain("pkill", script); // a pattern kill here would match this very shell

        var prepare = WslConnection.BuildPrepareScript("tok", @"C:\t\payload.tar.gz", false, "abc", 1, null);
        Assert.StartsWith(RemoteConnectionBase.RecordDeployerScript, prepare);
        Assert.EndsWith(RemoteConnectionBase.ClearDeployerScript, prepare);
    }

    [Fact]
    public void SshSwapAndStart_StartsOnlyAnInstallOfThisFlavor()
    {
        // After a rolled-back swap the previous install is started — but only when it is of the
        // flavor this connect would start; never the other flavor's payload with this one's command.
        var script = WorkspaceConnection.BuildSwapAndStartScript(RemoteHostLayout.For(null), "tok", "'/h/u.tar.gz'",
            useFd: true, "START");
        Assert.Contains("[ \"$_DS\" = kept ] && [ -f \"$_D/.version-fd\" ] && [ -f \"$_D/BeagleTerm.SessionServer.dll\" ]", script);
        Assert.Contains("then START; else echo 'FAILED: no session server is installed'; fi", script);
    }

    /// <summary>
    /// The daemon's startup log lives in the instance's own install directory under the user's home. It was
    /// <c>/tmp/beagle-term-daemon-&lt;uid&gt;-&lt;instance&gt;.log</c>: a predictable name in a directory every user can write,
    /// so another user could make it first (readable by them, or a link to a file of ours the start then appended to).
    /// </summary>
    [Fact]
    public void DaemonLog_IsInTheInstancesOwnDirectory_NeverSharedTemp()
    {
        Assert.Equal("$HOME/.beagle-term/daemon-start.log", WslConnection.DaemonLogPathFor("default"));
        Assert.Equal("$HOME/.beagle-term-e2e/daemon-start.log", WslConnection.DaemonLogPathFor("e2e"));
        // Normalised, so it is safe inside the double quotes every use site wraps it in.
        var hostile = WslConnection.DaemonLogPathFor("a\"b; rm -rf /");
        Assert.StartsWith("$HOME/.beagle-term-", hostile);
        Assert.DoesNotContain("\"", hostile);
        Assert.DoesNotContain(" ", hostile);
        Assert.DoesNotContain(";", hostile);
        Assert.Equal(2, hostile.Count(c => c == '/'));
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
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(sh))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"printf '%s' {PosixShell.Quote(value)}");

        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds));

        Assert.Equal(value, output);
    }

    private static string? FindShell()
    {
        foreach (var candidate in new[] { "/bin/sh", @"C:\Program Files\Git\bin\sh.exe" })
            if (File.Exists(candidate)) return candidate;
        return null;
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
}
