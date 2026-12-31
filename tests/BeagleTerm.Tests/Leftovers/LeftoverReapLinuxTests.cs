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
        using var bound = TestTimeouts.HangToken();
        while (await File.ReadAllTextAsync($"/proc/{pid}/cmdline", bound.Token) != "tail\0-f\0/dev/null\0")
            await Task.Delay(10, bound.Token);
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

    /// <summary>
    /// An agent ends and leaves a server, a tail and a job it detached. The first two are ended after the grace; the job is left alone
    /// while a client is connected to it, and ended once it has been idle for long enough.
    /// </summary>
    [SkippableFact]
    public async Task WhatAnAgentLeaves_IsEnded_AndADetachedJobOnlyOnceItIsIdle()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash") && File.Exists("/usr/bin/nohup") && File.Exists("/usr/bin/python3"),
            "needs Linux /proc, bash, nohup and python3");
        var instance = "lefttest" + Guid.NewGuid().ToString("N")[..8];
        // Blocks in accept: no processor time while nobody calls.
        const string serve = "import socket; s=socket.create_server(('127.0.0.1',0)); print(s.getsockname()[1], flush=True)\nwhile True: c=s.accept(); c[0].recv(1)";
        var psi = new ProcessStartInfo("/bin/bash")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList =
            {
                "-c", $"export CLAUDE_PID=$$ BEAGLE_PROCESS_ID=term-a BEAGLETERM_INSTANCE={instance} SERVE; "
                    + "python3 -c \"$SERVE\" >/dev/null </dev/null 2>&1 & echo $!; tail -f /dev/null >/dev/null </dev/null 2>&1 & echo $!; "
                    + "nohup python3 -c \"$SERVE\" </dev/null 2>/dev/null & echo $!",
            },
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var v in Scrubbed) psi.Environment.Remove(v);
        psi.Environment["SERVE"] = serve;
        var pids = new List<int>();
        using var agent = Process.Start(psi)!;
        try
        {
            async Task<int> NumberAsync() => int.Parse((await agent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))!);
            var numbers = new List<int>();
            for (var i = 0; i < 4; i++) numbers.Add(await NumberAsync()); // three pids and, once the job serves, its port, last
            pids.AddRange(numbers.Take(3));
            await agent.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
            await UntilItIsTheTailAsync(pids[1]);
            var job = pids[2];

            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
            using var watch = new LeftoverWatch(LinuxLeftoverHost.Create(snapshot: AgentProcessDetector.Snapshot)!,
                () => new HashSet<string> { "term-a" }, () => new HashSet<int>(), instance: instance, time: time);

            async Task<List<int>> SweepAsync(TimeSpan span)
            {
                var look = TimeSpan.FromMinutes(1);
                var ended = new List<int>();
                for (var left = span; left > TimeSpan.Zero; left -= look)
                {
                    time.Advance(look);
                    var sweep = watch.SweepAsync(CancellationToken.None);
                    using var bound = TestTimeouts.HangToken();
                    while (!sweep.IsCompleted) { await Task.Delay(10, bound.Token); time.Advance(TimeSpan.FromMilliseconds(100)); }
                    ended.AddRange((await sweep).Select(e => e.Pid));
                }
                return ended;
            }

            using (var client = new System.Net.Sockets.TcpClient())
            {
                await client.ConnectAsync(System.Net.IPAddress.Loopback, numbers[3]).WaitAsync(TestTimeouts.Hang);
                Assert.Equal(pids.Take(2).Order(), (await SweepAsync(LeftoverWatch.IdleFor * 2)).Order());
                Assert.True(Alive(job), "a job somebody is connected to works");
                Assert.Equal((job, "detached"), Assert.Single(watch.List().Select(e => (e.Pid, e.Kind))));
            }
            Assert.Equal([job], await SweepAsync(LeftoverWatch.IdleFor * 2)); // it still listens: that alone is no work
        }
        finally
        {
            foreach (var pid in pids)
                try { Process.GetProcessById(pid).Kill(); } catch (Exception) { /* already gone */ }
        }
    }

    /// <summary>
    /// A living agent's shell leaves followers behind. The one whose pipe nobody reads is ended by the watch's own second sweep; the one that
    /// is read, the one that writes to a file, the agent's own child, which nobody reads either, and one a living program writes into, stay. They are <c>cat</c>s that wait for
    /// input which never comes: some versions of <c>tail</c> notice by themselves that their reader has gone, and would end before the watch looks.
    /// </summary>
    [SkippableFact]
    public async Task AFollowerNobodyReads_IsEnded_WhileItsAgentRuns()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash") && File.Exists("/usr/bin/mkfifo"), "needs Linux /proc, bash and mkfifo");
        using var temp = TestTempDir.Create("leftover-unread");
        var instance = "lefttest" + Guid.NewGuid().ToString("N")[..8];
        // The inner bash is the tool shell that ends. Opened for reading and writing, the FIFO never says that it is over.
        const string agentScript = """
            export CLAUDE_PID=$$
            mkfifo wait
            bash -c 'cat <>wait 2>/dev/null > >(exec sleep 0.01) & echo $!
                     cat <>wait 2>/dev/null > >(exec cat >/dev/null) & echo $!
                     cat <>wait 2>/dev/null >kept.log & echo $!
                     sleep 600 | cat 2>/dev/null > >(exec sleep 0.01) & echo $!'
            cat <>wait 2>/dev/null > >(exec sleep 0.01) & echo $!
            read -r
            """;
        var psi = new ProcessStartInfo("/bin/bash")
        {
            WorkingDirectory = temp.Path, ArgumentList = { "-c", agentScript },
            RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false,
        };
        foreach (var v in Scrubbed) psi.Environment.Remove(v);
        psi.Environment["BEAGLE_PROCESS_ID"] = "term-a";
        psi.Environment["BEAGLETERM_INSTANCE"] = instance;
        var pids = new List<int>();
        using var agent = Process.Start(psi)!;
        try
        {
            for (var i = 0; i < 5; i++) pids.Add(int.Parse((await agent.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))!));
            var (unread, read, toFile, fed, child) = (pids[0], pids[1], pids[2], pids[3], pids[4]);
            var host = LinuxLeftoverHost.Create(snapshot: AgentProcessDetector.Snapshot)!;
            using (var bound = TestTimeouts.HangToken())
                while (!host.OutputIsUnread(unread) || !host.OutputIsUnread(child) || !host.OutputIsUnread(fed)
                    || pids.Any(p => File.ReadAllText($"/proc/{p}/cmdline") != "cat\0")) await Task.Delay(10, bound.Token);
            Assert.False(host.OutputIsUnread(read));
            Assert.False(host.OutputIsUnread(toFile));
            Assert.Empty(host.InputWriters()(unread)!);
            var writer = Assert.Single(host.InputWriters()(fed)!);
            pids.Add(writer);
            Assert.NotEqual(fed, writer);

            var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
            using var watch = new LeftoverWatch(host, () => new HashSet<string> { "term-a" }, () => new HashSet<int>(), instance: instance, time: time);
            Assert.Empty(await watch.SweepAsync(CancellationToken.None).WaitAsync(TestTimeouts.Hang));
            Assert.Equal((unread, "clear"), Assert.Single(watch.List().Select(e => (e.Pid, e.Kind))));

            time.Advance(LeftoverWatch.Interval);
            var sweep = watch.SweepAsync(CancellationToken.None);
            using (var bound = TestTimeouts.HangToken())
                while (!sweep.IsCompleted) { await Task.Delay(10, bound.Token); time.Advance(TimeSpan.FromMilliseconds(100)); }
            Assert.Equal(unread, Assert.Single(await sweep).Pid);
            Assert.False(Alive(unread));
            Assert.True(Alive(read), "one that is read stays");
            Assert.True(Alive(toFile), "one that writes to a file stays");
            Assert.True(Alive(fed) && Alive(writer), "one that a living program writes into stays, and so does that program");
            Assert.True(Alive(child), "one whose parent runs stays");
            Assert.False(agent.HasExited);
            Assert.Empty(watch.List());
        }
        finally
        {
            foreach (var pid in pids)
                try { Process.GetProcessById(pid).Kill(); } catch (Exception) { /* already gone */ }
            try { agent.Kill(entireProcessTree: true); } catch (Exception) { /* already gone */ }
        }
    }

    [SkippableFact]
    public async Task ATerminalsProgram_IsSeenAsOne()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/script"), "needs Linux /proc and script(1)");
        var psi = new ProcessStartInfo("/usr/bin/script")
        {
            WorkingDirectory = AppContext.BaseDirectory, ArgumentList = { "-qfc", "exec sleep 600", "/dev/null" },
            RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false,
        };
        using var script = Process.Start(psi)!;
        try
        {
            var host = LinuxLeftoverHost.Create(snapshot: AgentProcessDetector.Snapshot)!;
            using var bound = TestTimeouts.HangToken();
            ProcFacts? inside = null;
            while (inside is not { IsOpenTerminal: true })
            {
                await Task.Delay(10, bound.Token);
                inside = host.Snapshot().Where(p => p.ParentPid == script.Id).Select(host.Read).FirstOrDefault(p => p is not null);
            }
        }
        finally { script.Kill(entireProcessTree: true); }
    }
}
