using System.Collections.Concurrent;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Integration;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The real job-control parent on a real Linux PTY, through the daemon's own RPCs: a program that
/// stops itself (what Ctrl+Z does) is reported suspended and makes no progress; process.resume
/// continues it in the foreground; and its exit code is still its own.
/// Skips visibly off Linux — Windows has no job control and keeps the direct launch.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class JobControlParentLinuxTests : IAsyncLifetime
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;

    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private ProcessNotificationRecorder _events = null!;
    private readonly ConcurrentQueue<string> _suspension = new();

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        // The injected-stream server never listens, so nothing starts the tick that finds a stop
        // no keystroke caused (this test's `kill -TSTP $$`). The real daemon starts it on listen.
        _server.Server.StartActivityPublisher();
        _events = new ProcessNotificationRecorder(_bridge);
        _bridge.NotificationReceived += OnNotification;
    }

    public async Task DisposeAsync()
    {
        _bridge.NotificationReceived -= OnNotification;
        _events.Dispose();
        await _server.DisposeAsync();
    }

    private void OnNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        if (e.Method is "process.suspended" or "process.resumed") _suspension.Enqueue(e.Method);
    }

    private int _pid;

    private async Task WaitForSuspensionAsync(int count)
    {
        var deadline = DateTime.UtcNow + Budget;
        while (_suspension.Count < count)
        {
            if (DateTime.UtcNow > deadline)
            {
                string stat;
                try { stat = File.ReadAllText($"/proc/{_pid}/stat"); } catch (Exception ex) { stat = ex.Message; }
                throw new TimeoutException($"expected {count} suspension notices, got [{string.Join(", ", _suspension)}]; " +
                    $"pid {_pid} stat '{stat.Trim()}', this process {Environment.ProcessId}");
            }
            await Task.Delay(25);
        }
    }

    private async Task<string> SpawnAsync(string script, bool jobControl = true)
    {
        var sm = await _bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "local", sessionKey = $"jobctl-{Guid.NewGuid():N}" });
        Assert.False(sm.IsError, sm.Error?.Message);
        var smId = sm.Result!.Value.GetProperty("sessionManagerId").GetString()!;
        var spawn = await _bridge.SendRequestAsync("process.spawn", new
        {
            sessionManagerId = smId, command = "sh", args = new[] { "-c", script }, cols = 80, rows = 24, jobControl,
        });
        Assert.False(spawn.IsError, spawn.Error?.Message);
        if (spawn.Result!.Value.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var p)) _pid = p;
        return spawn.Result!.Value.GetProperty("processId").GetString()!;
    }

    [SkippableFact]
    public async Task AStoppedProgram_IsSuspended_UntilResumed_ThenFinishesWithItsOwnExitCode()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && JobControlParent.FindBash() is not null,
            "Job control is Linux-only (and needs /bin/bash); run the Linux tier.");

        // Twice, because a second stop is the case a plain `fg` got wrong (a stopped job breaks a loop).
        var id = await SpawnAsync("printf 'one\\n'; kill -TSTP $$; printf 'two\\n'; kill -TSTP $$; printf 'three\\n'; exit 7");

        await _events.WaitForOutputAsync(id, "one", Budget);
        await WaitForSuspensionAsync(1);
        Assert.Equal("process.suspended", _suspension.Last());
        await Task.Delay(300);
        Assert.DoesNotContain("two", _events.Output(id)); // stopped means stopped
        Assert.False(_events.HasExited(id));

        var resume = await _bridge.SendRequestAsync("process.resume", new { processId = id });
        Assert.False(resume.IsError, resume.Error?.Message);
        Assert.True(resume.Result!.Value.GetProperty("resumed").GetBoolean());
        await _events.WaitForOutputAsync(id, "two", Budget);

        await WaitForSuspensionAsync(3); // resumed, then suspended again
        var second = await _bridge.SendRequestAsync("process.resume", new { processId = id });
        Assert.True(second.Result!.Value.GetProperty("resumed").GetBoolean());

        Assert.Equal(7, await _events.WaitForExitAsync(id, Budget));
        Assert.Contains("three", _events.Output(id));
        // The wrapper's own job notices never reach the screen.
        Assert.DoesNotContain("Stopped", _events.Output(id));
    }

    /// <summary>
    /// An interrupt that reaches the stopped parent itself (it holds the terminal then) waits for the resume.
    /// Uncaught, it ended the parent the moment it was continued, and the program with it.
    /// </summary>
    [SkippableFact]
    public async Task AnInterruptWhileStopped_DoesNotEndTheProgramOnResume()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && JobControlParent.FindBash() is not null,
            "Job control is Linux-only (and needs /bin/bash); run the Linux tier.");

        var id = await SpawnAsync("kill -TSTP $$; printf 'two\\n'; exit 7");
        await WaitForSuspensionAsync(1);
        Assert.True(BeagleTerm.Utilities.UnixSignal.Send(_pid, 2));

        var resume = await _bridge.SendRequestAsync("process.resume", new { processId = id });
        Assert.True(resume.Result!.Value.GetProperty("resumed").GetBoolean());
        Assert.Equal(7, await _events.WaitForExitAsync(id, Budget));
        Assert.Contains("two", _events.Output(id));
    }

    [SkippableFact]
    public async Task AHeadlessOperation_GetsNoParent_SoAStopIsDiscardedInsteadOfFreezingTheTree()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && JobControlParent.FindBash() is not null,
            "Job control is Linux-only (and needs /bin/bash); run the Linux tier.");

        // The same stop the first test honours. Under the parent it stops the job and the parent stops
        // itself until process.resume — for an operation (`beaglectl op start`, jobControl: false)
        // nobody sends one, and the whole tree sits in state T. Launched directly, the program's group
        // is orphaned and the kernel discards the stop, so it runs on to its own exit.
        var id = await SpawnAsync("printf 'one\\n'; kill -TSTP $$; printf 'two\\n'; exit 4", jobControl: false);

        Assert.Equal(4, await _events.WaitForExitAsync(id, Budget));
        Assert.Contains("two", _events.Output(id));
        Assert.Empty(_suspension);
    }

    [SkippableFact]
    public async Task Resume_OfAProgramThatWasNeverStopped_IsAPlainNo()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && JobControlParent.FindBash() is not null,
            "Job control is Linux-only (and needs /bin/bash); run the Linux tier.");

        var id = await SpawnAsync("printf 'ready\\n'; sleep 5");
        await _events.WaitForOutputAsync(id, "ready", Budget);

        var resume = await _bridge.SendRequestAsync("process.resume", new { processId = id });
        Assert.False(resume.IsError, resume.Error?.Message);
        Assert.False(resume.Result!.Value.GetProperty("resumed").GetBoolean());
        Assert.Empty(_suspension);
        await _bridge.SendRequestAsync("process.kill", new { processId = id });
    }
}
