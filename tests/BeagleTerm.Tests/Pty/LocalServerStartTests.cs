using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A session server that is slow to start is waited for and never ended: it may hold the terminals it has just taken over
/// from a crashed one. Real processes, because whether one is still running is the whole question.
/// </summary>
public sealed class LocalServerStartTests
{
    /// <summary>
    /// A "server" that says where it serves once <paramref name="go"/> exists. It then <c>exec</c>s its wait, so the
    /// server IS the process the test kills: a child <c>sleep 60</c> outlived <c>Kill()</c> of the shell and the test run.
    /// </summary>
    private static DetachedProcess SlowServer(string go)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-NoProfile", "-Command", $"while (-not (Test-Path -LiteralPath '{go}')) {{ Start-Sleep -Milliseconds 50 }}; 'the-socket'; Start-Sleep 60" } }
            : new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-c", $"while [ ! -e '{go}' ]; do sleep 0.05; done; echo the-socket; exec sleep 60" } };
        psi.RedirectStandardOutput = psi.RedirectStandardError = psi.RedirectStandardInput = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        return DetachedProcess.FromManaged(psi);
    }

    [Fact]
    public async Task OneThatIsSlow_IsLeftRunning_AndTheNextAttemptWaitsForTheSameOne()
    {
        using var dir = TestTempDir.Create("slow");
        var go = dir.File("go");
        var started = 0;
        var starts = new LocalServerStart(() => { started++; return SlowServer(go); });
        var server = starts.GetOrStart();
        try
        {
            // A window that has heard nothing for a while, and a request whose own deadline passed. Each used to kill it.
            var gaveUp = await Assert.ThrowsAsync<LocalServerUnavailableException>(
                () => starts.WaitAsync(server, TimeSpan.FromMilliseconds(50), CancellationToken.None));
            Assert.Contains("left running", gaveUp.Message);
            using (var request = new CancellationTokenSource(50))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starts.WaitAsync(server, TestTimeouts.Hang, request.Token));

            Assert.False(server.Process.HasExited);
            Assert.Same(server, starts.Pending);
            Assert.Same(server, starts.GetOrStart());
            Assert.Equal(1, started);

            // Two wait; it answers; one of them owns it.
            var both = new[] { starts.WaitAsync(server, TestTimeouts.Hang, default), starts.WaitAsync(server, TestTimeouts.Hang, default) };
            await File.WriteAllTextAsync(go, "");
            var answers = await Task.WhenAll(both);
            Assert.All(answers, a => Assert.Equal("the-socket", a.Line));
            Assert.Single(answers, a => a.Mine);
            Assert.Null(starts.Pending);
            Assert.False(server.Process.HasExited);
        }
        finally
        {
            server.Process.Kill();
            server.Process.Dispose();
        }
    }

    [Fact]
    public async Task TheUsersRestart_EndsThatOne_AndTheNextAttemptStartsAnother()
    {
        using var dir = TestTempDir.Create("never");
        var never = dir.File("never");
        var starts = new LocalServerStart(() => SlowServer(never));
        var changes = 0;
        starts.Changed += (_, _) => changes++;
        var stuck = starts.GetOrStart();
        using var stuckProcess = Process.GetProcessById(stuck.Process.Id);
        var waiting = starts.WaitAsync(stuck, TestTimeouts.Hang, default);

        Assert.Null(starts.EndAtTheUsersRequest());

        await Assert.ThrowsAsync<LocalServerUnavailableException>(() => waiting);
        await stuckProcess.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Null(starts.Pending);
        Assert.Equal(2, changes);
        Assert.Equal("It has started.", starts.EndAtTheUsersRequest());

        var another = starts.GetOrStart();
        Assert.NotSame(stuck, another);
        Assert.Null(starts.EndAtTheUsersRequest());
    }

    [Fact]
    public async Task OneThatEndsWithoutAWord_IsForgotten_SoTheNextAttemptStartsAnother()
    {
        var starts = new LocalServerStart(() =>
        {
            var psi = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "/c", "exit 1" } }
                : new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-c", "exit 1" } };
            psi.RedirectStandardOutput = psi.RedirectStandardError = psi.RedirectStandardInput = true;
            psi.UseShellExecute = false;
            return DetachedProcess.FromManaged(psi);
        });
        var (line, mine) = await starts.WaitAsync(starts.GetOrStart(), TestTimeouts.Hang, default);
        Assert.Null(line);
        Assert.True(mine);
        Assert.Null(starts.Pending);
    }
}
