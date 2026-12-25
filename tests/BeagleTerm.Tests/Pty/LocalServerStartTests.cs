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

    /// <summary>One that says its problem until <paramref name="go"/> exists, then serves, or ends when <paramref name="serves"/> is false.</summary>
    private static DetachedProcess HeldServer(string go, bool serves)
    {
        var line = BeagleTerm.Store.StoreProblemLine.Write("close the other program");
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-NoProfile", "-Command", $"while (-not (Test-Path -LiteralPath '{go}')) {{ '{line}'; Start-Sleep -Milliseconds 100 }}; {(serves ? "'the-socket'; Start-Sleep 60" : "exit 5")}" } }
            : new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-c", $"while [ ! -e '{go}' ]; do echo '{line}'; sleep 0.1; done; {(serves ? "echo the-socket; exec sleep 60" : "exit 5")}" } };
        psi.RedirectStandardOutput = psi.RedirectStandardError = psi.RedirectStandardInput = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        return DetachedProcess.FromManaged(psi);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneThatSaysWhatItWaitsFor_IsWaitedFor_AndItsReasonIsKeptUntilOneServes(bool serves)
    {
        using var dir = TestTempDir.Create("held");
        var go = dir.File("go");
        var starts = new LocalServerStart(() => HeldServer(go, serves));
        var said = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        starts.Changed += (_, _) => { if (starts.Problem is not null) said.TrySetResult(); };
        var server = starts.GetOrStart();
        try
        {
            var waiting = starts.WaitAsync(server, TestTimeouts.Hang, default);
            await said.Task.WaitAsync(TestTimeouts.Hang);
            Assert.Equal("close the other program", starts.Problem);
            Assert.False(waiting.IsCompleted);

            await File.WriteAllTextAsync(go, "");
            var (line, mine) = await waiting;
            Assert.True(mine);
            if (serves)
            {
                Assert.Equal("the-socket", LocalSessionBridge.SocketPathOf(server.Process, line, server.Said.Problem));
                Assert.Null(starts.Problem);
                return;
            }
            var why = Assert.Throws<LocalServerUnavailableException>(() => LocalSessionBridge.SocketPathOf(server.Process, line, server.Said.Problem));
            Assert.Equal("close the other program", why.Message);
            Assert.Equal("close the other program", starts.Problem);
            starts.Served();
            Assert.Null(starts.Problem);
        }
        finally
        {
            try { server.Process.Kill(); } catch (InvalidOperationException) { }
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
