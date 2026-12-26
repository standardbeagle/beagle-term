using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Leftovers;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Leftovers;

/// <summary>
/// The real host end to end, on Linux: a fake agent (a bash that exports <c>CLAUDE_PID=$$</c>, as Claude Code does for its
/// tools) leaves a detached <c>tail -f</c> and exits. The watch, judging this host's real <c>/proc</c>, ends that tail —
/// and leaves an unrelated tail, a tman run's tail and another instance's tail, all left by the same dead agent, running.
///
/// <para>The watch is given an instance name of its own, so it cannot judge anything else on the machine running the test
/// (every real terminal carries another instance), and its own process table read rather than the shared one.</para>
/// </summary>
[Trait("Category", "Integration")]
public class LeftoverReapLinuxTests
{
    private static readonly string[] Scrubbed =
        ["BEAGLE_PROCESS_ID", "BEAGLE_PROCESS_TOKEN", "BEAGLETERM_INSTANCE", "CLAUDE_PID", "CLAUDE_CODE_SESSION_ID", "CLAUDECODE", "TMAN_RUN_ID"];

    /// <summary>Runs a fake agent that starts a detached <c>tail -f /dev/null</c> carrying <paramref name="exports"/> and exits; the tail's pid.</summary>
    private static async Task<int> OrphanTailAsync(string exports)
    {
        var psi = new ProcessStartInfo("/bin/bash")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { "-c", $"export CLAUDE_PID=$$ {exports}; setsid tail -f /dev/null </dev/null >/dev/null 2>&1 & echo $!" },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var v in Scrubbed) psi.Environment.Remove(v);
        using var agent = Process.Start(psi)!;
        var line = await agent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
        await agent.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        var pid = int.Parse(line!.Trim());
        await UntilItIsTheTailAsync(pid);
        return pid;
    }

    /// <summary>
    /// Bash names the pid when it forks. Until that child has become <c>tail</c>, <c>/proc</c> still shows bash's own first
    /// environment, without the exports: a look at that moment rightly finds nothing of ours, and the next one finds it.
    /// </summary>
    private static async Task UntilItIsTheTailAsync(int pid)
    {
        var waited = Stopwatch.StartNew();
        string command;
        while ((command = await File.ReadAllTextAsync($"/proc/{pid}/cmdline")) != "tail\0-f\0/dev/null\0")
        {
            Assert.True(waited.Elapsed < TestTimeouts.Hang, $"pid {pid} did not become the tail; it is '{command.Replace('\0', ' ')}'");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Runs a fake agent that starts a detached, non-dumpable job (as <c>codex exec</c> is) and exits; the job then
    /// spawns a helper. Returns (job pid, helper pid).
    /// </summary>
    private static async Task<(int Job, int Helper)> DetachedJobAsync(string exports)
    {
        const string job = "import ctypes,subprocess,time,sys; ctypes.CDLL(None).prctl(4,0,0,0,0); "
            + "p=subprocess.Popen(['tail','-f','/dev/null']); print(p.pid, flush=True); time.sleep(600)";
        var psi = new ProcessStartInfo("/bin/bash")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { "-c", $"export CLAUDE_PID=$$ {exports}; setsid python3 -c \"{job}\" </dev/null 2>/dev/null & echo $!; sleep 0.5" },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var v in Scrubbed) psi.Environment.Remove(v);
        using var agent = Process.Start(psi)!;
        var jobPid = int.Parse((await agent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))!.Trim());
        var helperPid = int.Parse((await agent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))!.Trim());
        await agent.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        return (jobPid, helperPid);
    }

    [SkippableFact]
    public async Task ADetachedJobsHelper_AfterItsAgentEnded_IsNeverEnded()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash") && File.Exists("/usr/bin/setsid") && File.Exists("/usr/bin/python3"),
            "needs Linux /proc, bash, setsid and python3");
        var instance = "lefttest" + Guid.NewGuid().ToString("N")[..8];
        var pids = new List<int>();
        try
        {
            var (job, helper) = await DetachedJobAsync($"BEAGLE_PROCESS_ID=term-a BEAGLETERM_INSTANCE={instance}");
            pids.AddRange([helper, job]);
            Assert.True(Alive(job) && Alive(helper));

            var host = LinuxLeftoverHost.Create(snapshot: AgentProcessDetector.Snapshot)!;
            using var watch = new LeftoverWatch(host, () => new HashSet<string>(), () => new HashSet<int>(), instance: instance);
            watch.OnTerminalEnded("term-a");

            Assert.DoesNotContain(watch.List(), e => e.Kind == "clear");
            var (reaped, _) = await watch.ReapNowAsync(null, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            Assert.Empty(reaped);
            Assert.Empty(await watch.SweepAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
            Assert.True(Alive(helper), "the live job's helper was left running");
            Assert.True(Alive(job), "the live job was left running");
        }
        finally
        {
            foreach (var pid in pids)
                try { Process.GetProcessById(pid).Kill(); } catch (Exception) { /* already gone */ }
        }
    }

    private static bool Alive(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var state = stat[(stat.LastIndexOf(')') + 2)..][0];
            return state is not ('Z' or 'X');
        }
        catch (IOException) { return false; }
    }

    [SkippableFact]
    public async Task AFakeAgentsDetachedTail_IsReaped_AndNothingElseIs()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash") && File.Exists("/usr/bin/setsid"), "needs Linux /proc, bash and setsid");
        var instance = "lefttest" + Guid.NewGuid().ToString("N")[..8];
        var pids = new List<int>();
        Process? unrelated = null;
        try
        {
            var leftover = await OrphanTailAsync($"BEAGLE_PROCESS_ID=term-a BEAGLETERM_INSTANCE={instance}");
            var tmanRun = await OrphanTailAsync($"BEAGLE_PROCESS_ID=term-a BEAGLETERM_INSTANCE={instance} TMAN_RUN_ID=r-test");
            var otherInstance = await OrphanTailAsync("BEAGLE_PROCESS_ID=term-a BEAGLETERM_INSTANCE=someoneelse");
            pids.AddRange([leftover, tmanRun, otherInstance]);
            var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("tail")) { WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-f", "/dev/null" }, UseShellExecute = false };
            foreach (var v in Scrubbed) psi.Environment.Remove(v);
            unrelated = Process.Start(psi)!;

            var host = LinuxLeftoverHost.Create(snapshot: AgentProcessDetector.Snapshot)!;
            using var watch = new LeftoverWatch(host, () => new HashSet<string> { "term-a" }, () => new HashSet<int>(), instance: instance);

            var listed = watch.List();
            var entry = Assert.Single(listed);
            Assert.Equal(leftover, entry.Pid);
            Assert.Equal("clear", entry.Kind);
            Assert.Equal("term-a", entry.Terminal);

            var (reaped, _) = await watch.ReapNowAsync(null, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
            Assert.Equal(leftover, Assert.Single(reaped).Pid);
            for (var i = 0; i < 50 && Alive(leftover); i++) await Task.Delay(100);

            Assert.False(Alive(leftover), "the agent's detached tail was ended");
            Assert.True(Alive(tmanRun), "a tman run's process is tman's");
            Assert.True(Alive(otherInstance), "another instance's process is that instance's");
            Assert.True(Alive(unrelated.Id), "a tail started outside BeagleTerm is not ours");
            Assert.Empty(watch.List());
        }
        finally
        {
            foreach (var pid in pids)
                try { Process.GetProcessById(pid).Kill(); } catch (Exception) { /* already gone */ }
            try { unrelated?.Kill(); } catch (Exception) { /* already gone */ }
            unrelated?.Dispose();
        }
    }
}
