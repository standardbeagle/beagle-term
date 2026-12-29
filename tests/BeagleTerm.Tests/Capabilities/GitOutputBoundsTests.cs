using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// Regression tests for the Git capability's output/editor bounds: unbounded stdout
/// capture, an unbounded network wait, and the interactive editor git otherwise blocks on.
/// </summary>
public sealed class GitOutputBoundsTests
{
    [Fact]
    public async Task RunGitAsync_PinsNonInteractiveEditor()
    {
        using var dirTmp = TestTempDir.Create("git-editor");
        var dir = dirTmp.Path;
        var result = await new GitService().RunGitAsync(["var", "GIT_EDITOR"], dir);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("true", result.Stdout.Trim());
    }

    [Fact]
    public async Task RunGitAsync_CapsCapturedStdout()
    {
        var huge = new string('x', (int)GitServiceBase.MaxCapturedOutputBytes + 1024);
        var sut = new GitStatusService((_, _, _, _) => Task.FromResult((huge, "", 0)));

        var result = await sut.RunGitAsync(["status"], Environment.CurrentDirectory);

        Assert.True(result.StdoutTruncated);
        Assert.Equal(GitServiceBase.MaxCapturedOutputBytes, result.Stdout.Length);
    }

    [Fact]
    public async Task GetDiff_TruncatedOutput_IsFlagged()
    {
        var hunk = "diff --git a/f b/f\n@@ -1 +1 @@\n-old\n+new\n";
        var huge = string.Concat(Enumerable.Repeat(hunk, 250_000));
        var sut = new GitStatusService((_, _, _, _) => Task.FromResult((huge, "", 0)));

        var diff = await sut.GetDiff(Environment.CurrentDirectory);

        Assert.True(diff.Truncated);
    }

    [Fact]
    public async Task RunCappedAsync_DeadlineKillsProcessAndReportsTimeout()
    {
        var outcome = await ProcessRunner.RunCappedAsync("pwsh",
            ["-NoProfile", "-Command", "Start-Sleep -Seconds 30"], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(2) });

        Assert.True(outcome.TimedOut);
        Assert.Equal(-1, outcome.ExitCode);
    }

    [Fact]
    public async Task RunCappedAsync_NullStdinGivesChildEof()
    {
        var outcome = await ProcessRunner.RunCappedAsync("pwsh",
            ["-NoProfile", "-Command", "[Console]::In.ReadToEnd() | Out-Null"], CancellationToken.None,
            new ProcessRunner.Options
            {
                Timeout = TestTimeouts.Hang,
                NullStandardInput = true,
            });

        Assert.False(outcome.TimedOut);
        Assert.Equal(0, outcome.ExitCode);
    }

    [Fact]
    public async Task RunCappedAsync_TruncatesOversizedOutputAndStillDrains()
    {
        const long cap = 4096;
        var outcome = await ProcessRunner.RunCappedAsync("pwsh",
            ["-NoProfile", "-Command", "[Console]::Out.Write('x' * 100000)"], CancellationToken.None,
            new ProcessRunner.Options
            {
                Timeout = TestTimeouts.Hang,
                MaxOutputBytes = cap,
            });

        Assert.False(outcome.TimedOut);
        Assert.Equal(0, outcome.ExitCode);
        Assert.True(outcome.Truncated);
        Assert.True(outcome.Stdout.Length <= cap,
            $"captured {outcome.Stdout.Length} chars over the {cap} cap");
    }

    [Fact]
    public async Task InvokeAsync_NetworkRequestFailsAtTheDeadline()
    {
        using var request = JsonDocument.Parse("{}");
        var proxy = new GitProxy(new NeverRespondingBridge(),
            TimeSpan.FromMilliseconds(100));

        var result = await proxy.InvokeAsync(GitCapabilityMethods.Fetch, request.RootElement, "/repo");

        Assert.Null(result.Payload);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(GitCapabilityMethods.Rebase)]
    [InlineData(GitCapabilityMethods.RebaseContinue)]
    [InlineData(GitCapabilityMethods.RebaseSkip)]
    [InlineData(GitCapabilityMethods.RebaseAbort)]
    [InlineData(GitCapabilityMethods.CherryPick)]
    [InlineData(GitCapabilityMethods.Merge)]
    [InlineData(GitCapabilityMethods.HistoryApply)]
    [InlineData(GitCapabilityMethods.HistoryGoBack)]
    [InlineData(GitCapabilityMethods.HistoryPush)]
    [InlineData(GitCapabilityMethods.WorktreeRemove)]
    public void AnOperationThatMayTakeLong_HasNoDeadline(string method)
        => Assert.Null(new GitProxy(new NeverRespondingBridge()).TimeoutFor(method));

    [Fact]
    public void Pull_HasADeadline_UnlessItRebases()
    {
        var proxy = new GitProxy(new NeverRespondingBridge());
        using var plain = JsonDocument.Parse("{\"rebase\":false}");
        using var rebase = JsonDocument.Parse("{\"rebase\":true}");
        Assert.NotNull(proxy.TimeoutFor(GitCapabilityMethods.Pull, plain.RootElement));
        Assert.NotNull(proxy.TimeoutFor(GitCapabilityMethods.Status));
        Assert.Null(proxy.TimeoutFor(GitCapabilityMethods.Pull, rebase.RootElement));
    }

    [Theory]
    [InlineData("rebase", "main")]
    [InlineData("rebase", "--continue")]
    [InlineData("cherry-pick", "abc")]
    [InlineData("merge", "main")]
    [InlineData("pull", "--rebase")]
    [InlineData("checkout", "-B")]
    public void GitThatWritesCommitsOrFiles_IsNeverKilledForTakingLong(params string[] args)
        => Assert.Null(GitServiceBase.TimeoutFor(args));

    [Fact]
    public void OtherGitCommands_KeepTheirDeadline()
    {
        Assert.Equal(GitServiceBase.NetworkTimeout, GitServiceBase.TimeoutFor(["fetch"]));
        Assert.Equal(GitServiceBase.NetworkTimeout, GitServiceBase.TimeoutFor(["pull"]));
        Assert.Equal(GitServiceBase.LocalTimeout, GitServiceBase.TimeoutFor(["status"]));
    }

    private sealed class NeverRespondingBridge : ISessionBridge
    {
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new UnreachableException();
        }

        public Task SendNotificationAsync(string method, object? @params = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose() { }
    }
}
