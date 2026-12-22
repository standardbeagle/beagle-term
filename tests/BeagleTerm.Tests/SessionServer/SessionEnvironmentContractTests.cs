using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// One per-session environment (production-readiness B10). The environment panel used to write a
/// per-session overlay that `$env:` never read, `$env:` wrote the process environment every session
/// in the daemon shares, and native commands inherited whatever that was. Now the panel, the
/// runspace's Env: drive, native commands started in the runspace and processes spawned for the
/// session all share the session's own store — and the process environment is never written.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class SessionEnvironmentContractTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private CancellationTokenSource _cts = null!;
    private Task _handler = null!;
    private readonly string _dir = Directory.CreateTempSubdirectory("beagle-b10-").FullName;

    public async Task InitializeAsync()
    {
        // A nonzero port: private registry and transcript store, never the user's.
        _server = new BeagleTerm.SessionServer.SessionServer(port: 1);
        var s2c = new AnonymousPipeServerStream(PipeDirection.Out);
        var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2c.ClientSafePipeHandle);
        var c2s = new AnonymousPipeServerStream(PipeDirection.In);
        var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2s.ClientSafePipeHandle);

        var serverClient = new ServerClient(new StreamReader(c2s), new StreamWriter(s2c) { AutoFlush = true });
        var bridge = new SessionBridge(
            new StreamReader(s2cRead), new StreamWriter(c2sWrite) { AutoFlush = true }, "b10-test");
        bridge.StartReading();
        _bridge = bridge;
        _cts = new CancellationTokenSource();
        _handler = _server.HandleStreamClientAsync(serverClient, _cts.Token);

        var auth = string.IsNullOrEmpty(_server.AuthKey)
            ? await _bridge.SendRequestAsync("health", new { })
            : await _bridge.SendRequestAsync("auth", new { key = _server.AuthKey });
        Assert.False(auth.IsError, $"auth failed: {auth.Error?.Message}");
    }

    public async Task DisposeAsync()
    {
        _bridge.Dispose();
        await _cts.CancelAsync();
        try { await _handler.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* the client is gone either way */ }
        foreach (var sm in Managers.Values) sm.Dispose();
        // The daemon too: its state root (desktops.db, transcripts, ...) goes only with its DisposeAsync.
        await _server.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private ConcurrentDictionary<string, SessionManagerInstance> Managers =>
        _server.ManagerRegistryForTest.Managers;

    private async Task<(string Id, SessionManagerInstance Sm)> ConnectAsync(string sessionKey)
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey });
        Assert.False(connect.IsError, connect.Error?.Message);
        var id = connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
        return (id, Managers[id]);
    }

    // `& { … }` is not bash, so the command is never transpiled.
    private static async Task<string?> EvalAsync(SessionManagerInstance sm, string expression)
    {
        var errors = new List<string>();
        await sm.ExecuteAsync($"& {{ $global:b10Result = $({expression}) }}", _ => { }, _ => { }, errors.Add)
            .WaitAsync(TestTimeouts.Hang);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        return sm.GetVariableValue("b10Result") switch
        {
            null => null,
            System.Management.Automation.PSObject pso => pso.BaseObject?.ToString(),
            var other => other.ToString(),
        };
    }

    private static Task RunAsync(SessionManagerInstance sm, string command)
        => sm.ExecuteAsync($"& {{ {command} }}", _ => { }, _ => { }, _ => { }).WaitAsync(TestTimeouts.Hang);

    // By path on Unix: a bare `sh` / `cat` is ps-bash's own command (an alias), not a native child, and the session's
    // environment reaches a native child through the program lookup that an alias never takes.
    /// <summary>A native child that prints <paramref name="name"/> from ITS environment, bracketed.</summary>
    private static string NativeEcho(string name) => OperatingSystem.IsWindows()
        ? $"((cmd /c \"echo [%{name}%]\") | Out-String).Trim()"
        : $"((/bin/sh -c 'echo \"[${name}]\"') | Out-String).Trim()";

    /// <summary>What a native child prints for a variable it does not have.</summary>
    private static string Absent(string name) => OperatingSystem.IsWindows() ? $"[%{name}%]" : "[]";

    private async Task<JsonElement> PanelVariablesAsync(string sessionId)
    {
        var response = await _bridge.SendRequestAsync("ps.getEnvVars", new { sessionId });
        Assert.False(response.IsError, response.Error?.Message);
        return response.Result!.Value.GetProperty("variables");
    }

    private async Task PanelSetAsync(string sessionId, string name, string value)
    {
        var response = await _bridge.SendRequestAsync("ps.setEnvVar", new { name, value, sessionId });
        Assert.False(response.IsError, response.Error?.Message);
        Assert.True(response.Result!.Value.GetProperty("success").GetBoolean());
    }

    private async Task PanelDeleteAsync(string sessionId, string name)
    {
        var response = await _bridge.SendRequestAsync("ps.deleteEnvVar", new { name, sessionId });
        Assert.False(response.IsError, response.Error?.Message);
        Assert.True(response.Result!.Value.GetProperty("success").GetBoolean());
    }

    /// <summary>The daemon says what this computer is called (ComputerName); the GUI names the host by it.</summary>
    [Fact]
    public async Task Connect_ReportsTheComputersName()
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = "host-name-" + Guid.NewGuid().ToString("N") });
        Assert.False(connect.IsError, connect.Error?.Message);
        Assert.Equal(BeagleTerm.Utilities.ComputerName.Current, connect.Result!.Value.GetProperty("hostName").GetString());
    }

    [Fact]
    public async Task APanelWriteIsReadByTheNextCommandAndItsNativeChildren()
    {
        const string name = "BEAGLE_B10_PANEL";
        var (id, sm) = await ConnectAsync("b10-panel-write");

        await PanelSetAsync(id, name, "from-panel");

        Assert.Equal("from-panel", await EvalAsync(sm, $"$env:{name}"));
        Assert.Equal("from-panel", await EvalAsync(sm, $"(Get-Item Env:{name}).Value"));
        Assert.Equal("[from-panel]", await EvalAsync(sm, NativeEcho(name)));
        Assert.Null(Environment.GetEnvironmentVariable(name));
    }

    [Fact]
    public async Task ACommandWriteIsReadByThePanel_AndNeverReachesTheProcessEnvironment()
    {
        const string name = "BEAGLE_B10_COMMAND";
        var (id, sm) = await ConnectAsync("b10-command-write");

        await RunAsync(sm, $"$env:{name} = 'from-command'");

        var variables = await PanelVariablesAsync(id);
        Assert.True(variables.TryGetProperty(name, out var value), "the panel did not see the command's $env: write");
        Assert.Equal("from-command", value.GetString());
        Assert.Equal("from-command", sm.Env.Get(name));
        Assert.Null(Environment.GetEnvironmentVariable(name));

        // The other spellings of a write land in the same store.
        await RunAsync(sm, $"Set-Item Env:{name}_SETITEM 'via-set-item'; New-Item -Path Env:{name}_NEWITEM -Value 'via-new-item' | Out-Null");
        variables = await PanelVariablesAsync(id);
        Assert.Equal("via-set-item", variables.GetProperty(name + "_SETITEM").GetString());
        Assert.Equal("via-new-item", variables.GetProperty(name + "_NEWITEM").GetString());
        Assert.Null(Environment.GetEnvironmentVariable(name + "_SETITEM"));
    }

    [Fact]
    public async Task DeletionIsOneAct_FromEitherSide_IncludingAVariableTheProcessHas()
    {
        const string name = "BEAGLE_B10_DELETE";
        var (id, sm) = await ConnectAsync("b10-delete");

        // Panel deletes what a command set.
        await RunAsync(sm, $"$env:{name} = 'doomed'");
        await PanelDeleteAsync(id, name);
        Assert.Equal("False", await EvalAsync(sm, $"Test-Path Env:{name}"));
        Assert.Equal(Absent(name), await EvalAsync(sm, NativeEcho(name)));

        // A command deletes what the panel set, both spellings.
        await PanelSetAsync(id, name, "doomed-again");
        await RunAsync(sm, $"Remove-Item Env:{name}");
        Assert.False((await PanelVariablesAsync(id)).TryGetProperty(name, out _));
        await PanelSetAsync(id, name, "and-again");
        await RunAsync(sm, $"$env:{name} = $null");
        Assert.False((await PanelVariablesAsync(id)).TryGetProperty(name, out _));

        // A variable the daemon itself has: removed for this session (and its children) only.
        var inherited = new[] { "USERNAME", "USER", "LOGNAME", "HOME" }
            .First(n => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(n)));
        var processValue = Environment.GetEnvironmentVariable(inherited);
        await PanelDeleteAsync(id, inherited);
        Assert.False((await PanelVariablesAsync(id)).TryGetProperty(inherited, out _));
        Assert.Equal("False", await EvalAsync(sm, $"Test-Path Env:{inherited}"));
        Assert.Equal(Absent(inherited), await EvalAsync(sm, NativeEcho(inherited)));
        Assert.Equal(processValue, Environment.GetEnvironmentVariable(inherited));
    }

    [Fact]
    public async Task TwoManagersRunningAtOnceKeepTheirOwnValues_InTheRunspaceAndInTheirChildren()
    {
        const string name = "BEAGLE_B10_ISO";
        var (idA, a) = await ConnectAsync("b10-iso-A");
        var (idB, b) = await ConnectAsync("b10-iso-B");

        // Interleaved writes and native reads on both runspaces at once: under a swap of the
        // process environment one of them would read the other's value.
        string Loop(string value) =>
            $"@(1..6 | ForEach-Object {{ $env:{name} = '{value}'; {NativeEcho(name)} }}) -join ','";
        var results = await Task.WhenAll(EvalAsync(a, Loop("A")), EvalAsync(b, Loop("B")));

        Assert.Equal(string.Join(',', Enumerable.Repeat("[A]", 6)), results[0]);
        Assert.Equal(string.Join(',', Enumerable.Repeat("[B]", 6)), results[1]);
        Assert.Equal("A", (await PanelVariablesAsync(idA)).GetProperty(name).GetString());
        Assert.Equal("B", (await PanelVariablesAsync(idB)).GetProperty(name).GetString());
        Assert.Null(Environment.GetEnvironmentVariable(name));
    }

    [Fact]
    public async Task ModuleCodeReadsAndWritesTheSessionsEnvironment()
    {
        // ps-bash and the git functions are module code: a module's session state must reach the
        // same provider binding as the top level.
        const string name = "BEAGLE_B10_MODULE";
        var (id, sm) = await ConnectAsync("b10-module");
        await PanelSetAsync(id, name, "seen-by-module");

        await RunAsync(sm,
            "New-Module -Name B10Probe -ScriptBlock { " +
            $"function Get-B10 {{ $env:{name} }}; function Set-B10 {{ $env:{name}_OUT = 'set-by-module' }} " +
            "} | Import-Module -Global");

        Assert.Equal("seen-by-module", await EvalAsync(sm, "Get-B10"));
        await RunAsync(sm, "Set-B10");
        Assert.Equal("set-by-module", (await PanelVariablesAsync(id)).GetProperty(name + "_OUT").GetString());
        Assert.Null(Environment.GetEnvironmentVariable(name + "_OUT"));
    }

    [Fact]
    public async Task ANativeCommandKeepsItsExitCodeAndPipelineInput()
    {
        var (_, sm) = await ConnectAsync("b10-exitcode");
        await RunAsync(sm, "$env:BEAGLE_B10_EXIT = 'on'"); // the session now differs: natives go through the ticket

        var exit = OperatingSystem.IsWindows() ? "cmd /c exit 4" : "/bin/sh -c 'exit 4'";
        Assert.Equal("4:False", await EvalAsync(sm, $"{exit}; \"$LASTEXITCODE`:$?\""));

        var cat = OperatingSystem.IsWindows() ? "findstr x" : "/bin/cat";
        Assert.Equal("x-in", await EvalAsync(sm, $"(('x-in' | {cat}) | Out-String).Trim()"));
    }

    [Fact]
    public async Task ACommandOnlyTheSessionsPathHasIsFoundAndRunsWithTheSessionsEnvironment()
    {
        var (_, sm) = await ConnectAsync("b10-path");
        var tool = WriteTool("b10tool", "BEAGLE_B10_TOOL");
        var separator = OperatingSystem.IsWindows() ? ";" : ":";

        await RunAsync(sm,
            $"$env:PATH = '{_dir.Replace("'", "''")}{separator}' + $env:PATH; $env:BEAGLE_B10_TOOL = 'tool-env'");

        Assert.Equal("b10tool:tool-env", await EvalAsync(sm, "(b10tool | Out-String).Trim()"));
        Assert.DoesNotContain(_dir, Environment.GetEnvironmentVariable("PATH") ?? "");
        // And the spawn sites (process.spawn, session.create) find it the same way: their child
        // environment carries the session's PATH, which SpawnCommandResolver searches first.
        var childEnv = PtyEnvironment.Build(80, 24, sm.SnapshotEnvironmentOverlay());
        Assert.Equal(tool, SpawnCommandResolver.Resolve("b10tool", childEnv), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task AProcessSpawnedForTheSessionInheritsItsEnvironmentAndPath()
    {
        var (id, sm) = await ConnectAsync("b10-spawn");
        WriteTool("b10spawned", "BEAGLE_B10_SPAWN", writeTo: Path.Combine(_dir, "spawned.txt"));
        var separator = OperatingSystem.IsWindows() ? ";" : ":";

        await PanelSetAsync(id, "BEAGLE_B10_SPAWN", "spawn-env");
        await RunAsync(sm, $"$env:PATH = '{_dir.Replace("'", "''")}{separator}' + $env:PATH");

        // A bare name only the session's PATH has, started the way process.spawn starts a pipes child.
        var process = await sm.SpawnProcessAsync("b10spawned", null, 80, 24, null, usePty: false);
        var output = Path.Combine(_dir, "spawned.txt");
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        string? text = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                text = File.Exists(output) ? File.ReadAllText(output).Trim() : null;
                if (!string.IsNullOrEmpty(text)) break;
            }
            catch (IOException) { /* still being written */ }
            await Task.Delay(100);
        }
        Assert.Equal("b10spawned:spawn-env", text);
        Assert.NotNull(process);
    }

    [Fact]
    public async Task ThePanelAnswersWhileACommandIsRunning()
    {
        var (id, sm) = await ConnectAsync("b10-busy");
        await RunAsync(sm, "$env:BEAGLE_B10_BUSY = 'readable'");

        // The command says when it is running and runs until the test lets it go, so the proof is the
        // outcome — the panel answered while it was still running — never how fast either came.
        var gate = Path.Combine(_dir, "gate");
        var started = Path.Combine(_dir, "started");
        var running = sm.ExecuteAsync(
            $"& {{ Set-Content '{started}' 1; while (-not (Test-Path '{gate}')) {{ Start-Sleep -Milliseconds 50 }} }}",
            _ => { }, _ => { }, _ => { });
        try
        {
            using var hang = new CancellationTokenSource(TestTimeouts.Hang);
            while (!File.Exists(started) && !running.IsCompleted) await Task.Delay(20, hang.Token);
            Assert.False(running.IsCompleted, "the command ended before the test let it go");

            JsonElement variables;
            try
            {
                variables = await PanelVariablesAsync(id).WaitAsync(TestTimeouts.Hang);
            }
            catch (OperationCanceledException)
            {
                // The bridge gives up after 30 s with neither an answer nor a heartbeat. Seen once on a
                // Windows runner, cause unknown: these say whether the thread pool was the one stuck.
                throw new TimeoutException("the daemon was silent while a command ran " +
                    $"(command ended: {running.IsCompleted}, pool threads: {ThreadPool.ThreadCount}, " +
                    $"queued work: {ThreadPool.PendingWorkItemCount}, client loop ended: {_handler.IsCompleted})");
            }
            Assert.False(running.IsCompleted, "the panel answered only once the command had ended");
            Assert.Equal("readable", variables.GetProperty("BEAGLE_B10_BUSY").GetString());
        }
        finally
        {
            // Also when the test fails: a command left running would hold the runspace through the teardown.
            File.WriteAllText(gate, "");
        }
        await running.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task AnInvalidNameIsRefused()
    {
        var (id, _) = await ConnectAsync("b10-invalid");
        var response = await _bridge.SendRequestAsync("ps.setEnvVar", new { name = "A=B", value = "x", sessionId = id });
        Assert.False(response.IsError, response.Error?.Message);
        Assert.False(response.Result!.Value.GetProperty("success").GetBoolean());
    }

    /// <summary>
    /// A bash-mode line, the way sm.exec runs one: the routing decision first (a terminal would
    /// mean the line never reached the session), then the transpilation, then the session.
    /// </summary>
    private static async Task BashAsync(SessionManagerInstance sm, string command)
    {
        Assert.False(sm.ResolveCommandForPty(command).UsePty, $"`{command}` was routed to a terminal");
        var transpiled = sm.TranspileBash(command);
        Assert.True(transpiled is not null, $"`{command}` was not transpiled, so it would run as PowerShell text");
        var errors = new List<string>();
        await sm.ExecuteAsync(transpiled!, _ => { }, _ => { }, errors.Add).WaitAsync(TestTimeouts.Hang);
        Assert.True(errors.Count == 0, $"`{command}`: " + string.Join("\n", errors));
    }

    [Fact]
    public async Task BashExportAndAssignment_SetTheSessionsVariable_ForTheNextCommandAndForWhatItLaunches()
    {
        var (id, sm) = await ConnectAsync("bash-export");

        await BashAsync(sm, "export BEAGLE_BASH_EXPORT=bar");
        await BashAsync(sm, "BEAGLE_BASH_ASSIGN=plain");
        await BashAsync(sm, "export BEAGLE_BASH_SPACES=\"a b\" BEAGLE_BASH_QUOTES='say \"hi\"'");

        Assert.Equal("bar", await EvalAsync(sm, "$env:BEAGLE_BASH_EXPORT"));
        Assert.Equal("plain", await EvalAsync(sm, "$env:BEAGLE_BASH_ASSIGN"));
        Assert.Equal("a b", await EvalAsync(sm, "$env:BEAGLE_BASH_SPACES"));
        Assert.Equal("say \"hi\"", await EvalAsync(sm, "$env:BEAGLE_BASH_QUOTES"));

        // A native child of the next command, the panel, and every terminal opened afterwards.
        Assert.Equal("[bar]", await EvalAsync(sm, NativeEcho("BEAGLE_BASH_EXPORT")));
        Assert.Equal("[a b]", await EvalAsync(sm, NativeEcho("BEAGLE_BASH_SPACES")));
        Assert.Equal("bar", (await PanelVariablesAsync(id)).GetProperty("BEAGLE_BASH_EXPORT").GetString());
        var childEnv = PtyEnvironment.Build(80, 24, sm.SnapshotEnvironmentOverlay());
        Assert.Equal("bar", childEnv["BEAGLE_BASH_EXPORT"]);
        Assert.Equal("plain", childEnv["BEAGLE_BASH_ASSIGN"]);
        Assert.Equal("say \"hi\"", childEnv["BEAGLE_BASH_QUOTES"]);

        Assert.Null(Environment.GetEnvironmentVariable("BEAGLE_BASH_EXPORT"));
    }

    [SkippableFact]
    public async Task BashPathPrepend_AndAVenvStyleActivate_ReachTheProgramsTheSessionLaunches()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX PATH and an activate script");
        var (_, sm) = await ConnectAsync("bash-path");
        var bin = Directory.CreateDirectory(Path.Combine(_dir, "venv", "bin")).FullName;
        var tool = WriteTool("btvenvtool", "VIRTUAL_ENV");
        File.Move(tool, Path.Combine(bin, "btvenvtool"));
        tool = Path.Combine(bin, "btvenvtool");
        File.WriteAllText(Path.Combine(bin, "activate"),
            $"VIRTUAL_ENV='{Path.GetDirectoryName(bin)}'\nexport VIRTUAL_ENV\nPATH=\"$VIRTUAL_ENV/bin:$PATH\"\nexport PATH\n");

        await BashAsync(sm, $"export PATH={_dir}:$PATH");
        Assert.StartsWith(_dir + ":", await EvalAsync(sm, "$env:PATH"));

        await BashAsync(sm, $"source {Path.Combine(bin, "activate")}");
        Assert.StartsWith(bin + ":", await EvalAsync(sm, "$env:PATH"));
        // Run from the session, and started as a terminal is started.
        Assert.Equal($"btvenvtool:{Path.GetDirectoryName(bin)}", await EvalAsync(sm, "(btvenvtool | Out-String).Trim()"));
        var childEnv = PtyEnvironment.Build(80, 24, sm.SnapshotEnvironmentOverlay());
        Assert.Equal(tool, SpawnCommandResolver.Resolve("btvenvtool", childEnv));
        Assert.DoesNotContain(bin, Environment.GetEnvironmentVariable("PATH") ?? "");
    }

    /// <summary>
    /// An executable script named <paramref name="tool"/> in the test directory that prints
    /// "<paramref name="tool"/>:$<paramref name="variable"/>" (to <paramref name="writeTo"/> when given).
    /// </summary>
    private string WriteTool(string tool, string variable, string? writeTo = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(_dir, tool + ".cmd");
            var redirect = writeTo is null ? "" : $" > \"{writeTo}\"";
            File.WriteAllText(path, $"@echo {tool}:%{variable}%{redirect}\r\n");
            return path;
        }
        else
        {
            var path = Path.Combine(_dir, tool);
            var redirect = writeTo is null ? "" : $" > '{writeTo}'";
            File.WriteAllText(path, $"#!/bin/sh\necho \"{tool}:${variable}\"{redirect}\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
    }
}
