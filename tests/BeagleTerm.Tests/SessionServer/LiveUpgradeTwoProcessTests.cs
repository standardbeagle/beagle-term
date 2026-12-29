using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A live upgrade between two real session-server processes, as a deploy makes it: the built daemon runs with agents in its
/// terminals, the built <c>--upgrade-daemon</c> asks it to hand over, and the daemon it starts is asked what the first
/// one was asked. What is compared is what no output says again, so a daemon that makes a value up at its start is
/// caught here whatever the field: everything two daemons in one test process could share by accident is separate.
///
/// Its own HOME, runtime and temp directories (as ProcessTitleTests): it reaches no developer daemon, socket or file.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class LiveUpgradeTwoProcessTests : IDisposable
{
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");

    /// <summary>
    /// The daemon that hands over: this build's, or the one in <see cref="EarlierBuild"/>, as in a user's upgrade.
    /// </summary>
    private static readonly string FirstServerDll = Path.Combine(EarlierBuild.Directory ?? AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");

    /// <summary>What a window shows of a terminal and only the daemon knows.</summary>
    private static readonly string[] Compared =
    [
        "state", "phase", "evidence", "turnStartedAt", "outcome", "background", "lastOutputAt", "startedAt", "status", "progress",
        "progressState", "programStatus", "badges", "title", "mail", "name", "tags",
    ];

    private readonly DirectoryInfo _root = TestTemp.CreateSubdirectory("lu2p-");
    // Short: the socket path counts against sun_path's 108 bytes.
    private readonly ShortSocketDir _temp = ShortSocketDir.Create("2p"); // BEAGLE_RUNTIME_DIR: a configured runtime root is never fallen back from, so it must be short
    private string _runtime => _temp.Path;
    private readonly StringBuilder _stderr = new();

    private string SocketPath => Path.Combine(_runtime, "session-server.sock");

    public void Dispose()
    {
        _temp.Dispose();
        try { _root.Delete(recursive: true); } catch (IOException) { }
    }

    [SkippableFact]
    public async Task WhatTheDaemonKnowsOfAnAgentsTurn_IsTheSameAfterTheUpgrade()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade by descriptors is Linux-only");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        Assert.True(File.Exists(FirstServerDll), $"no session server in {EarlierBuild.Variable}");
        if (!OperatingSystem.IsLinux()) return;
        foreach (var dir in new[] { "home", "tmp" }) _root.CreateSubdirectory(dir);
        Directory.CreateDirectory(_runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var first = Start("--daemon", server: FirstServerDll);
        var successor = 0;
        try
        {
            string working, finished;
            Dictionary<string, string> workingBefore, finishedBefore;
            Stopwatch workingReported;
            await using (var client = await ConnectAsync(first))
            {
                var smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                    .GetProperty("sessionManagerId").GetString()!;
                (working, var workingToken) = await StartAgentAsync(client, smId, "working", busy: true);
                (finished, var finishedToken) = await StartAgentAsync(client, smId, "finished", busy: false);

                await HookAsync(client, working, workingToken, "UserPromptSubmit", ActivityClassifier.Working, null);
                workingReported = Stopwatch.StartNew();
                await HookAsync(client, finished, finishedToken, "UserPromptSubmit", ActivityClassifier.Working, null);
                LiveUpgradeTests.Result(await client.RequestAsync("process.reportActivity",
                    new { processId = working, callerToken = workingToken, status = "Running the tests", progressState = "normal" }), "status");
                LiveUpgradeTests.Result(await client.RequestAsync("msg.send",
                    new { to = working, text = "for later", callerToken = finishedToken }), "msg.send");
                await RowWhenAsync(client, finished, r => r["turnStartedAt"] != "null", "the turn to be seen");
                // A turn shorter than this ends without an outcome.
                await Task.Delay(ActivityPublisher.MinTurn + TimeSpan.FromSeconds(1));
                await HookAsync(client, finished, finishedToken, "Stop", ActivityClassifier.Idle, "All tests pass");

                finishedBefore = await RowWhenAsync(client, finished, r => r["outcome"] != "null", "the turn's outcome");
                workingBefore = await RowWhenAsync(client, working, r => r["turnStartedAt"] != "null" && r["mail"] == "{\"unread\":1}", "the turn and the mail");
            }

            using (var upgrade = Start("--upgrade-daemon", readOutput: true))
            {
                var said = await upgrade.StandardOutput.ReadToEndAsync().WaitAsync(TestTimeouts.Hang);
                await upgrade.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
                var ok = System.Text.RegularExpressions.Regex.Match(said, @"BEAGLE_UPGRADE=OK pid=(\d+) moved=2");
                Assert.True(ok.Success, $"the upgrade did not move both terminals: {said}\n{Errors()}");
                successor = int.Parse(ok.Groups[1].Value);
            }
            Assert.NotEqual(first.Id, successor);
            // Not WaitForExitAsync: with its output redirected that also waits for the pipe's end, and the successor holds it.
            await UntilAsync(() => Task.FromResult(first.HasExited), "the first daemon to exit");

            await using (var client = await ConnectAsync(null))
            {
                var health = LiveUpgradeTests.Result(await client.RequestAsync("health", new { }), "health");
                Assert.NotEmpty(health.GetProperty("predecessorInstanceIds").EnumerateArray());
                // Compared once the working report is older than AgentLifecycle.StaleAfter, as it is on a machine slow
                // enough that the upgrade ends after it: a turn that still holds then holds by its screen, not by its age.
                var stale = AgentLifecycle.StaleAfter + TimeSpan.FromSeconds(1) - workingReported.Elapsed;
                if (stale > TimeSpan.Zero) await Task.Delay(stale);
                // Twice: what it was handed, and what its own ticks make of it.
                for (var round = 0; round < 2; round++)
                {
                    Assert.Equal(Show(workingBefore), Show(await RowAsync(client, working)));
                    Assert.Equal(Show(finishedBefore), Show(await RowAsync(client, finished)));
                    await Task.Delay(ActivityPublisher.PollInterval * 2);
                }
                foreach (var id in new[] { working, finished })
                    await client.RequestAsync("process.kill", new { processId = id });
            }
        }
        finally
        {
            Stop(first.Id);
            if (successor > 0) Stop(successor);
        }
    }

    /// <summary>A run started with <c>bctl op start</c> that outlives the daemon it was started on: its result is the run's own.</summary>
    [SkippableFact]
    public async Task ARunThatEndsAfterTheUpgrade_KeepsItsResult()
    {
        Skip.IfNot(await ExitTrial.Answer.WaitAsync(TestTimeouts.Hang) == true, "this kernel tells only the parent how a process ended");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        if (!OperatingSystem.IsLinux()) return;
        foreach (var dir in new[] { "home", "tmp" }) _root.CreateSubdirectory(dir);
        Directory.CreateDirectory(_runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var go = Path.Combine(_root.FullName, "go");

        using var first = Start("--daemon", server: FirstServerDll);
        var successor = 0;
        try
        {
            var runs = new Dictionary<string, string>();
            await using (var client = await ConnectAsync(first))
            {
                var smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                    .GetProperty("sessionManagerId").GetString()!;
                foreach (var ending in new[] { "exit 0", "exit 3" })
                    runs[ending] = LiveUpgradeTests.Result(await client.RequestAsync("process.spawn", new
                    {
                        sessionManagerId = smId, command = "/bin/sh", launch = "operation", cols = 80, rows = 24,
                        args = new[] { "-c", $"while [ ! -e '{go}' ]; do sleep 0.05; done; {ending}" },
                    }), "process.spawn").GetProperty("processId").GetString()!;
            }

            using (var upgrade = Start("--upgrade-daemon", readOutput: true))
            {
                var said = await upgrade.StandardOutput.ReadToEndAsync().WaitAsync(TestTimeouts.Hang);
                await upgrade.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
                var ok = System.Text.RegularExpressions.Regex.Match(said, @"BEAGLE_UPGRADE=OK pid=(\d+) moved=2");
                Assert.True(ok.Success, $"the upgrade did not move both runs: {said}\n{Errors()}");
                successor = int.Parse(ok.Groups[1].Value);
            }

            await using (var client = await ConnectAsync(null))
            {
                await File.WriteAllTextAsync(go, "");
                async Task<string> EndOf(string ending)
                {
                    var op = LiveUpgradeTests.Result(await client.RequestAsync("operation.wait",
                        new { operationId = OperationStore.IdForProcess(runs[ending]), timeoutMs = 20_000 }), "operation.wait");
                    return $"{op.GetProperty("state")} {op.GetProperty("exitCode")} {op.GetProperty("outcome").GetProperty("outcome")}";
                }
                Assert.Equal($"exited 0 {BeagleTerm.Utilities.RunOutcome.Ok.Outcome}", await EndOf("exit 0"));
                Assert.Equal($"exited 3 {BeagleTerm.Utilities.RunOutcome.FailedVerdict}", await EndOf("exit 3"));
            }
        }
        finally
        {
            Stop(first.Id);
            if (successor > 0) Stop(successor);
        }
    }

    /// <summary>
    /// Terminals that ignore the hangup hold the teardown for seconds each, and whoever sent the stop signal may never send
    /// another: the daemon ends anyway (<see cref="StopSignals.TeardownBound"/>).
    /// </summary>
    [SkippableFact]
    public async Task AStopSignal_EndsTheDaemon_AlsoWhenItsTerminalsIgnoreTheHangup()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "signals are sent with kill");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        if (!OperatingSystem.IsLinux()) return;
        foreach (var dir in new[] { "home", "tmp" }) _root.CreateSubdirectory(dir);
        Directory.CreateDirectory(_runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var log = Path.Combine(_root.FullName, "server.log");
        var pidFiles = Enumerable.Range(0, 3).Select(i => Path.Combine(_root.FullName, $"stubborn-{i}")).ToArray();

        using var daemon = Start("--daemon");
        try
        {
            await using (var client = await ConnectAsync(daemon))
            {
                var smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                    .GetProperty("sessionManagerId").GetString()!;
                foreach (var file in pidFiles)
                    LiveUpgradeTests.Result(await client.RequestAsync("process.spawn", new
                    {
                        sessionManagerId = smId, command = "/bin/bash", cols = 80, rows = 24,
                        args = new[] { "-c", $"trap '' HUP; echo $$ > '{file}.new'; mv '{file}.new' '{file}'; while :; do sleep 0.2; done" },
                    }), "process.spawn");
                await UntilAsync(() => Task.FromResult(pidFiles.All(File.Exists) && File.ReadAllText(log).Contains(StopSignals.ReadyLine)),
                    "the terminals to run and the daemon to handle signals");
            }

            using (var kill = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("kill"), ["-TERM", daemon.Id.ToString()]) { WorkingDirectory = AppContext.BaseDirectory })!)
                await kill.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
            await daemon.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);

            Assert.Equal(0, daemon.ExitCode);
            Assert.Contains("stop signal: the teardown is not done", await File.ReadAllTextAsync(log));
        }
        finally
        {
            Stop(daemon.Id);
            foreach (var file in pidFiles.Where(File.Exists)) Stop(int.Parse(await File.ReadAllTextAsync(file)));
        }
    }

    /// <summary>
    /// An idle <c>/claude</c> chat, which ends with the daemon (no PTY host here), does not stand in the way of an upgrade and is
    /// there for its window to resume, also when its init line lists more tools than one buffer holds.
    /// </summary>
    [SkippableFact]
    public async Task AnIdleChatWithManyTools_IsNoImpact_AndCanBeResumedAfterTheUpgrade()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "live upgrade by descriptors is Linux-only");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        if (!OperatingSystem.IsLinux()) return;
        const string conversation = "f0e1d2c3-b4a5-4697-8877-665544332211";
        foreach (var dir in new[] { "home", "tmp" }) _root.CreateSubdirectory(dir);
        Directory.CreateDirectory(_runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var program = Path.Combine(_root.CreateSubdirectory("chat").FullName, "claude");
        await File.WriteAllTextAsync(program + ".init", $"{{\"type\":\"system\",\"subtype\":\"init\",\"cwd\":\"/\",\"session_id\":\"{conversation}\","
            + $"\"tools\":[\"{new string('t', 100_000)}\"]}}\n{{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"done\"}}\n");
        await File.WriteAllTextAsync(program, "#!/bin/bash\ncat \"$0.init\"\ncat > /dev/null\n");
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var first = Start("--daemon");
        var successor = 0;
        try
        {
            string chat;
            await using (var client = await ConnectAsync(first))
            {
                var smId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                    .GetProperty("sessionManagerId").GetString()!;
                chat = LiveUpgradeTests.Result(await client.RequestAsync("process.spawn", new
                {
                    sessionManagerId = smId, command = program, usePty = false, cols = 80, rows = 24,
                    args = new[] { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose" },
                }), "process.spawn").GetProperty("processId").GetString()!;
                var preview = "";
                await UntilAsync(async () => (preview = LiveUpgradeTests.Result(await client.RequestAsync("server.shutdownPreview",
                    new { liveUpgrade = true }), "server.shutdownPreview").GetRawText()).Contains("\"resumes\":1"), "the chat to be one that resumes", () => preview);
                Assert.Contains("\"noImpact\":true", preview);
            }

            using (var upgrade = Start("--upgrade-daemon", readOutput: true))
            {
                var said = await upgrade.StandardOutput.ReadToEndAsync().WaitAsync(TestTimeouts.Hang);
                await upgrade.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
                var ok = System.Text.RegularExpressions.Regex.Match(said, @"BEAGLE_UPGRADE=OK pid=(\d+)");
                Assert.True(ok.Success, $"the upgrade failed: {said}\n{Errors()}");
                successor = int.Parse(ok.Groups[1].Value);
            }

            await using (var client = await ConnectAsync(null))
            {
                var sessionId = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                    .GetProperty("sessionManagerId").GetString()!;
                var listed = LiveUpgradeTests.Result(await client.RequestAsync("sm.listProcesses",
                    new { sessionId, resumeFor = new[] { chat } }), "sm.listProcesses");
                var record = listed.GetProperty("resumable").GetProperty(chat).GetRawText();
                Assert.Contains("--resume", record);
                Assert.Contains(conversation, record);
            }
        }
        finally
        {
            Stop(first.Id);
            if (successor > 0) Stop(successor);
        }
    }

    /// <summary>
    /// A program called <c>claude</c> that draws once and waits, and the token the daemon gave its terminal. One that is
    /// <paramref name="busy"/> draws Claude Code's busy marker, as a real one does for as long as its turn runs: without it
    /// the screen is a settled idle prompt, which ends a working report after <see cref="AgentLifecycle.StaleAfter"/>
    /// (an Esc ends a turn with no Stop), and the turn read as finished on any machine slow enough to compare after that.
    /// </summary>
    private async Task<(string ProcessId, string Token)> StartAgentAsync(DaemonWireClient client, string smId, string name, bool busy)
    {
        var dir = _root.CreateSubdirectory(name).FullName;
        var (program, tokenFile) = (Path.Combine(dir, "claude"), Path.Combine(dir, "token"));
        var marker = busy ? "* Working... (esc to interrupt)\\r\\n" : "";
        await File.WriteAllTextAsync(program,
            $"#!/bin/bash\nprintf '\\033]0;{name} session\\007{name} is here\\r\\n{marker}'\nprintf '%s' \"$BEAGLE_PROCESS_TOKEN\" > '{tokenFile}.new' && mv '{tokenFile}.new' '{tokenFile}'\ncat > /dev/null\n");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var spawned = LiveUpgradeTests.Result(await client.RequestAsync("process.spawn",
            new { sessionManagerId = smId, command = program, args = Array.Empty<string>(), cols = 80, rows = 24 }), "process.spawn");
        var id = spawned.GetProperty("processId").GetString()!;
        // What became of it says why, when it does not come: a program that never ran, one that ended, or one that waits.
        await UntilAsync(() => Task.FromResult(File.Exists(tokenFile)), $"{name} to start",
            () => $"{Started(spawned)}\n{string.Join('\n', File.ReadLines(Path.Combine(_root.FullName, "server.log")).TakeLast(20))}");
        await RowWhenAsync(client, id, r => r["title"].Contains(name), $"{name}'s title");
        return (id, await File.ReadAllTextAsync(tokenFile));
    }

    /// <summary>The process behind a spawn as the kernel has it now, and what the daemon answered.</summary>
    private static string Started(JsonElement spawned)
    {
        if (!spawned.TryGetProperty("pid", out var pid) || pid.ValueKind != JsonValueKind.Number) return $"spawned: {spawned.GetRawText()}";
        string Proc(string file)
        {
            try { return File.ReadAllText($"/proc/{pid.GetInt32()}/{file}").Replace('\0', ' ').Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.GetType().Name; }
        }
        return $"pid {pid}: cmdline={Proc("cmdline")} wchan={Proc("wchan")}\n{Proc("status")}\nspawned: {spawned.GetRawText()}";
    }

    private static async Task HookAsync(DaemonWireClient client, string processId, string token, string hook, string state, string? evidence)
    {
        var reply = LiveUpgradeTests.Result(await client.RequestAsync("process.reportActivity", new
        {
            processId, callerToken = token, hook = ClaudeHookScope.Agent, state, evidence, lifecycle = "hook:" + hook, @event = hook,
        }), hook);
        Assert.False(reply.TryGetProperty("ignored", out var ignored), $"{hook} was ignored: {ignored}");
    }

    /// <summary>Every compared field, so a failure names the one that differs (a dictionary's message shows five).</summary>
    private static string Show(Dictionary<string, string> row) => string.Join("\n", row.Select(f => $"{f.Key}={f.Value}"));

    private static async Task<Dictionary<string, string>> RowAsync(DaemonWireClient client, string processId)
    {
        var list = LiveUpgradeTests.Result(await client.RequestAsync("process.listActivity", new { window = true }), "process.listActivity");
        var row = list.GetProperty("processes").EnumerateArray().Single(p => p.GetProperty("processId").GetString() == processId);
        return Compared.ToDictionary(f => f, f => row.TryGetProperty(f, out var v) ? v.GetRawText() : "null");
    }

    private async Task<Dictionary<string, string>> RowWhenAsync(DaemonWireClient client, string processId,
        Func<Dictionary<string, string>, bool> done, string what)
    {
        var row = await RowAsync(client, processId);
        await UntilAsync(async () => done(row = await RowAsync(client, processId)), what,
            () => string.Join(", ", row.Select(f => $"{f.Key}={f.Value}")));
        return row;
    }

    private async Task UntilAsync(Func<Task<bool>> done, string what, Func<string>? last = null)
    {
        var waited = Stopwatch.StartNew();
        while (!await done())
        {
            if (waited.Elapsed > TestTimeouts.Hang) Assert.Fail($"timed out waiting for {what}\n{last?.Invoke()}\n{Errors()}");
            await Task.Delay(50);
        }
    }

    private async Task<DaemonWireClient> ConnectAsync(Process? starting)
    {
        await UntilAsync(() => starting is { HasExited: true }
            ? throw new InvalidOperationException($"the daemon exited before binding its socket:\n{Errors()}")
            : Task.FromResult(File.Exists(SocketPath) && File.Exists(SocketPath + ".key")), "the daemon's socket");
        var client = await DaemonWireClient.ConnectSocketAsync(SocketPath);
        LiveUpgradeTests.Result(await client.RequestAsync("auth", new { key = (await File.ReadAllTextAsync(SocketPath + ".key")).Trim() }), "auth");
        return client;
    }

    private string Errors() { lock (_stderr) return _stderr.ToString(); }

    private Process Start(string mode, bool readOutput = false, string? server = null)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("dotnet"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { server ?? ServerDll, mode },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var setting in BeagleTerm.Utilities.PathSettings.All) psi.Environment.Remove(setting.Variable);
        foreach (var name in new[] { "BEAGLETERM_INSTANCE", "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            psi.Environment.Remove(name);
        psi.Environment["HOME"] = Path.Combine(_root.FullName, "home");
        psi.Environment["TMPDIR"] = Path.Combine(_root.FullName, "tmp");
        psi.Environment["BEAGLE_RUNTIME_DIR"] = _runtime;
        psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(_root.FullName, "server.log");
        psi.Environment["BEAGLE_SPARE_HOST"] = "off";
        psi.Environment["BEAGLE_PTY_HOST"] = "off";

        var p = Process.Start(psi)!;
        p.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (_stderr) _stderr.AppendLine(line); };
        p.BeginErrorReadLine();
        if (!readOutput)
        {
            p.OutputDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
        }
        return p;
    }

    private static void Stop(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            p.WaitForExit(TestTimeouts.Hang);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* it is gone */ }
    }
}
