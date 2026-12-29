using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.HubGuard;
using Xunit;
using ProcInfo = BeagleTerm.SessionServer.AgentProcessDetector.ProcInfo;

namespace BeagleTerm.Tests.HubGuard;

/// <summary>
/// The hub step guard's rule (<see cref="HubStepGuard"/>): which build and test steps an AGENT may run on a host whose
/// tman config sets a run-ceiling, which run there under tman's cap, and which are refused with the host's own advice.
/// A step the user typed is never judged. (2026-12-18: codex sessions ran raw `go test` / `go vet` on the agent hub at
/// 80-86% CPU, 46-81% CPU stall, outside every guard: the PreToolUse hook covers Claude Code only.)
/// </summary>
public class HubStepGuardTests
{
    private const string HubConfig = """
        queue "hub-steps" { cores 2; mem "10g" }
        run-ceiling { mem "2g"; cores 2; override-env "FLEET_HUB_OK"; advice "this is the agent hub: run it on a runner, fleet-run --dirty -- '<command>'" }
        """;

    private static HubStepGuard.TmanConfig Hub => HubStepGuard.TmanConfig.Parse(HubConfig)!;

    [Theory]
    [InlineData("go", "test ./...", "Heavy")]
    [InlineData("go", "vet -tags chromee2e ./internal/proxy/ ./a ./b ./c", "Heavy")]
    [InlineData("go", "test -c -tags chromee2e ./...", "Heavy")]
    [InlineData("go", "test -run TestX ./internal/proxy/", "Small")]
    [InlineData("go", "build -o out .", "Small")]
    [InlineData("go", "env GOPATH", "NotAStep")]
    [InlineData("go", "list -json ./...", "NotAStep")]
    [InlineData("go", "version", "NotAStep")]
    [InlineData("dotnet", "test", "Heavy")]
    [InlineData("dotnet", "build -c Release", "Heavy")]
    [InlineData("dotnet", "--info", "NotAStep")]
    [InlineData("dotnet", "tool list", "NotAStep")]
    [InlineData("pnpm", "test", "Heavy")]
    [InlineData("pnpm", "test src/a.test.ts", "Small")]
    [InlineData("npm", "run build", "Heavy")]
    [InlineData("pnpm", "--filter web build", "Heavy")]
    [InlineData("npm", "install", "NotAStep")]
    [InlineData("pnpm", "dev", "NotAStep")]
    [InlineData("cargo", "test", "Heavy")]
    [InlineData("cargo", "build --release", "Heavy")]
    [InlineData("cargo", "fmt", "NotAStep")]
    [InlineData("pytest", "-q", "Heavy")]
    [InlineData("pytest", "-q tests/", "Heavy")]
    [InlineData("pytest", "-q test_tmp_sweep.py", "Small")]
    [InlineData("pytest", "-q tests/test_a.py::test_one", "Small")]
    [InlineData("make", "", "Heavy")]
    [InlineData("make", "-j8 all", "Heavy")]
    [InlineData("make", "--version", "NotAStep")]
    [InlineData("make", "-n all", "NotAStep")]
    [InlineData("go", "--help", "NotAStep")]
    public void Classify_weighs_a_step_as_the_hub_policy_does(string tool, string args, string expected) =>
        Assert.Equal(expected, HubStepGuard.Classify(tool, Split(args)).ToString());

    [Fact]
    public void An_agents_heavy_step_is_refused_with_the_hosts_advice_naming_the_command()
    {
        var d = HubStepGuard.Decide("go", "/usr/local/go/bin/go", Split("test ./..."), tman: "/usr/bin/tman",
            agent: "codex", hubOk: false, Hub);
        Assert.Equal("refuse", d.Action);
        Assert.Null(d.Exec);
        Assert.Contains("fleet-run --dirty -- 'go test ./...'", d.Message);
        Assert.Contains("codex", d.Message);
        Assert.Contains("FLEET_HUB_OK=1", d.Message);
    }

    [Fact]
    public void An_agents_small_step_runs_under_tmans_cap_in_the_hub_steps_queue()
    {
        var d = HubStepGuard.Decide("go", "/usr/local/go/bin/go", Split("test ./internal/proxy/"), tman: "/usr/bin/tman",
            agent: "claude", hubOk: false, Hub);
        Assert.Equal("capped", d.Action);
        Assert.Equal(new[] { "/usr/bin/tman", "run", "--queue", "hub-steps", "--", "/usr/local/go/bin/go", "test", "./internal/proxy/" }, d.Exec);
    }

    [Fact]
    public void A_small_step_without_a_hub_steps_queue_runs_capped_with_no_queue()
    {
        var cfg = HubStepGuard.TmanConfig.Parse("run-ceiling { mem \"2g\" }")!;
        var d = HubStepGuard.Decide("pytest", "/usr/bin/pytest", Split("test_a.py"), tman: "/usr/bin/tman", agent: "agy", hubOk: false, cfg);
        Assert.Equal(new[] { "/usr/bin/tman", "run", "--no-queue", "--", "/usr/bin/pytest", "test_a.py" }, d.Exec);
    }

    [Fact]
    public void A_small_step_with_no_tman_reachable_runs_as_it_is()
    {
        var d = HubStepGuard.Decide("go", "/usr/local/go/bin/go", Split("vet ."), tman: null, agent: "claude", hubOk: false, Hub);
        Assert.Equal("run", d.Action);
        Assert.Equal(new[] { "/usr/local/go/bin/go", "vet", "." }, d.Exec);
    }

    [Theory]
    [InlineData(null, false)]   // the user typed it: never judged
    [InlineData("codex", true)] // FLEET_HUB_OK=1: the agent says this step needs this machine
    public void A_step_the_user_typed_or_one_the_override_names_runs_as_it_is(string? agent, bool hubOk)
    {
        var d = HubStepGuard.Decide("make", "/usr/bin/make", Split("-j8"), tman: "/usr/bin/tman", agent, hubOk, Hub);
        Assert.Equal("run", d.Action);
        Assert.Equal(new[] { "/usr/bin/make", "-j8" }, d.Exec);
    }

    [Fact]
    public void Advice_without_a_command_placeholder_is_followed_by_the_command()
    {
        var cfg = HubStepGuard.TmanConfig.Parse("run-ceiling { mem \"2g\"; advice \"build elsewhere\" }")!;
        var d = HubStepGuard.Decide("cargo", "/usr/bin/cargo", Split("test"), "/usr/bin/tman", "opencode", false, cfg);
        Assert.Contains("build elsewhere", d.Message);
        Assert.Contains("cargo test", d.Message);
    }

    [Fact]
    public void A_command_with_a_space_or_quote_is_quoted_for_the_shell_inside_the_advice()
    {
        var d = HubStepGuard.Decide("go", "/g", ["test", "-run", "Test A", "./..."], "/t", "codex", false, Hub);
        Assert.Contains("fleet-run --dirty -- 'go test -run \"Test A\" ./...'", d.Message);
    }

    [Fact]
    public void The_tman_config_is_read_for_its_ceiling_override_advice_and_queue()
    {
        var c = Hub;
        Assert.Equal("FLEET_HUB_OK", c.OverrideEnv);
        Assert.True(c.HasHubSteps);
        Assert.StartsWith("this is the agent hub", c.Advice);
        Assert.Null(HubStepGuard.TmanConfig.Parse("queue \"default\" { cores 4 }"));   // no run-ceiling: not a hub
        Assert.Null(HubStepGuard.TmanConfig.Parse("// run-ceiling { mem \"2g\" }"));    // a comment is not one
        Assert.Null(HubStepGuard.TmanConfig.Parse("run-ceiling { mem \"2g\" }")!.OverrideEnv);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData("off", true, false)]
    [InlineData("on", false, true)]
    public void The_guard_is_on_where_tman_sets_a_run_ceiling_unless_the_daemon_is_told_otherwise(string? daemonSays, bool hub, bool on) =>
        Assert.Equal(on, HubStepGuard.Enabled(hub ? Hub : null, daemonSays));

    [Fact]
    public void The_override_counts_only_as_1_in_the_askers_own_environment()
    {
        Assert.True(HubStepGuard.HubOk(new Dictionary<string, string> { ["FLEET_HUB_OK"] = "1" }, "FLEET_HUB_OK"));
        Assert.False(HubStepGuard.HubOk(new Dictionary<string, string> { ["FLEET_HUB_OK"] = "1" }, null));   // tman names none: none counts
        Assert.False(HubStepGuard.HubOk(new Dictionary<string, string> { ["FLEET_HUB_OK"] = "0" }, "FLEET_HUB_OK"));
        Assert.False(HubStepGuard.HubOk(new Dictionary<string, string>(), "FLEET_HUB_OK"));
    }

    // ---- who started it: BeagleTerm's process identity, walked from the asker up to the daemon ----------------

    private static Func<int, ProcInfo?> Table(params ProcInfo[] ps) => pid => ps.FirstOrDefault(p => p.Pid == pid);

    [Fact]
    public void A_step_under_an_agent_in_one_of_this_daemons_terminals_is_the_agents()
    {
        var lookup = Table(
            new ProcInfo(100, 1, "dotnet", ["BeagleTerm.SessionServer.dll"]),   // the daemon
            new ProcInfo(200, 100, "bash", []),                                  // the terminal's shell
            new ProcInfo(300, 200, "node", ["/usr/lib/codex/bin/codex.js"]),     // the agent
            new ProcInfo(400, 300, "bash", ["-lc", "go test ./..."]),            // its tool shell
            new ProcInfo(500, 400, "bctl", ["guard", "run", "go"]));             // the shim, the asker
        Assert.Equal("codex", HubStepGuard.Above(500, daemonPid: 100, lookup).Agent);
    }

    [Fact]
    public void A_step_the_user_typed_at_a_terminals_shell_has_no_agent_above_it()
    {
        var lookup = Table(
            new ProcInfo(100, 1, "dotnet", []),
            new ProcInfo(200, 100, "bash", []),
            new ProcInfo(500, 200, "bctl", ["guard", "run", "go"]));
        Assert.Null(HubStepGuard.Above(500, 100, lookup).Agent);
    }

    [Fact]
    public void The_walk_stops_at_the_daemon_so_an_agent_that_started_the_daemon_is_not_counted()
    {
        var lookup = Table(
            new ProcInfo(50, 1, "claude", []),
            new ProcInfo(100, 50, "dotnet", []),
            new ProcInfo(200, 100, "bash", []),
            new ProcInfo(500, 200, "bctl", []));
        Assert.Null(HubStepGuard.Above(500, 100, lookup).Agent);
    }

    [Fact]
    public void A_process_outside_this_daemons_terminals_is_not_its_to_judge()
    {
        var lookup = Table(
            new ProcInfo(50, 1, "claude", []),
            new ProcInfo(500, 50, "bctl", []));
        Assert.Null(HubStepGuard.Above(500, 100, lookup).Agent);
    }

    // ---- once: tman's shim hands a step back to the guard, so what runs under tman is the tool itself ------------

    private const string Shim = "/home/dev/.local/share/tman/shims/go";
    private const string Go = "/usr/local/go/bin/go";

    [Fact]
    public void A_capped_step_is_the_tool_itself_never_tmans_shim()
    {
        var d = HubStepGuard.Decide("go", Shim, Split("vet ."), "/usr/bin/tman", "claude", false, Hub, bare: Go);
        Assert.Equal(new[] { "/usr/bin/tman", "run", "--queue", "hub-steps", "--", Go, "vet", "." }, d.Exec);
    }

    [Theory]
    [InlineData("claude", "vet .", false)]
    [InlineData("claude", "env GOPATH", false)]
    [InlineData("claude", "test ./...", true)]
    [InlineData(null, "test ./...", false)]
    public void A_step_already_under_tman_run_is_the_tool_itself_and_not_wrapped_again(string? agent, string args, bool hubOk)
    {
        var d = HubStepGuard.Decide("go", Shim, Split(args), "/usr/bin/tman", agent, hubOk, Hub, bare: Go, inTmanRun: true);
        Assert.Equal("run", d.Action);
        Assert.Equal([Go, .. Split(args)], d.Exec);
    }

    [Fact]
    public void An_agents_heavy_step_under_its_own_tman_run_is_still_refused() =>
        Assert.Equal("refuse", HubStepGuard.Decide("go", Shim, Split("test ./..."), "/usr/bin/tman", "claude", false, Hub, bare: Go, inTmanRun: true).Action);

    [Theory]
    [InlineData(null, "test .", false)]      // the user's
    [InlineData("claude", "test .", true)]   // overridden
    [InlineData("claude", "env", false)]     // not a step
    public void A_step_that_runs_as_it_is_still_goes_through_tmans_shim(string? agent, string args, bool hubOk) =>
        Assert.Equal(Shim, HubStepGuard.Decide("go", Shim, Split(args), "/usr/bin/tman", agent, hubOk, Hub, bare: Go).Exec![0]);

    [Theory]
    [InlineData("run", true)]
    [InlineData("watch", false)]
    public void A_tman_run_between_the_agent_and_its_step_is_seen(string verb, bool expected)
    {
        var lookup = Table(
            new ProcInfo(100, 1, "dotnet", []),
            new ProcInfo(200, 100, "claude", []),
            new ProcInfo(300, 200, "/home/dev/.local/bin/tman", [verb, "--queue", "hub-steps", "--", Shim, "vet", "."]),
            new ProcInfo(500, 300, "bctl", ["guard", "run", "go"]));
        Assert.Equal(new HubStepGuard.StepParents("claude", expected), HubStepGuard.Above(500, 100, lookup));
    }

    [Fact]
    public void A_tman_run_that_holds_the_agent_itself_does_not_count_as_the_steps()
    {
        var lookup = Table(
            new ProcInfo(100, 1, "dotnet", []),
            new ProcInfo(200, 100, "tman", ["run", "--no-queue", "--", "claude"]),
            new ProcInfo(300, 200, "claude", []),
            new ProcInfo(500, 300, "bctl", ["guard", "run", "go"]));
        Assert.Equal(new HubStepGuard.StepParents("claude", false), HubStepGuard.Above(500, 100, lookup));
    }

    // ---- the PATH half: shims the daemon writes, prepended to every terminal's PATH ---------------------------

    [Fact]
    public void The_shims_exec_bctl_guard_run_for_each_tool_and_are_rewritten_only_when_changed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var rootDir = TestTempDir.Create("hub-guard");
        var root = rootDir.Path;
        {
            var dir = HubStepGuard.EnsureShims(root, "/opt/bt/bctl");
            Assert.Equal(Path.Combine(root, HubStepGuard.ShimDirName), dir);
            foreach (var tool in HubStepGuard.Tools)
            {
                var text = File.ReadAllText(Path.Combine(dir!, tool));
                Assert.StartsWith("#!/bin/sh\n", text);
                Assert.Contains($"exec '/opt/bt/bctl' guard run '{tool}' -- \"$@\"", text);
                Assert.True((File.GetUnixFileMode(Path.Combine(dir!, tool)) & UnixFileMode.UserExecute) != 0);
            }
            var stamp = File.GetLastWriteTimeUtc(Path.Combine(dir!, "go"));
            File.SetLastWriteTimeUtc(Path.Combine(dir!, "go"), stamp.AddHours(-1));
            HubStepGuard.EnsureShims(root, "/opt/bt/bctl");
            Assert.Equal(stamp.AddHours(-1), File.GetLastWriteTimeUtc(Path.Combine(dir!, "go")));
            Assert.Empty(Directory.GetFiles(dir!, "*.tmp*"));
        }
    }

    [Fact]
    public void A_terminal_on_a_hub_gets_the_shim_directory_first_on_path_and_named()
    {
        if (OperatingSystem.IsWindows()) return;
        using var rootDir = TestTempDir.Create("hub-guard");
        var root = rootDir.Path;
        {
            var env = new Dictionary<string, string> { ["PATH"] = "/usr/local/bin:/usr/bin" };
            HubStepGuard.ApplyEnvironment(env, overlay: null, bctl: "/opt/bt/bctl", shimRoot: root, config: Hub, daemonSays: null);
            var dir = Path.Combine(root, HubStepGuard.ShimDirName);
            Assert.Equal($"{dir}:/usr/local/bin:/usr/bin", env["PATH"]);
            Assert.Equal(dir, env[HubStepGuard.DirVar]);
        }
    }

    [Theory]
    [InlineData(false, null, null)]   // not a hub
    [InlineData(true, "off", null)]   // the daemon was told off
    [InlineData(true, null, "off")]   // the session said off
    public void A_terminal_elsewhere_or_opted_out_is_left_alone(bool hub, string? daemonSays, string? sessionSays)
    {
        if (OperatingSystem.IsWindows()) return;
        using var rootDir = TestTempDir.Create("hub-guard");
        var root = rootDir.Path;
        {
            var env = new Dictionary<string, string> { ["PATH"] = "/usr/bin" };
            var overlay = sessionSays is null ? null : new Dictionary<string, string?> { [HubStepGuard.OptOutVar] = sessionSays };
            HubStepGuard.ApplyEnvironment(env, overlay, "/opt/bt/bctl", root, hub ? Hub : null, daemonSays);
            Assert.Equal("/usr/bin", env["PATH"]);
            Assert.False(env.ContainsKey(HubStepGuard.DirVar));
        }
    }

    // ---- the RPC: who started the step is read, never claimed --------------------------------------------------

    private static string AnswerJson(HubStepGuardRpcHandler h, string tool, string[] args, int pid) =>
        System.Text.Json.JsonSerializer.Serialize(h.Answer(tool, "/b/" + tool, args, pid, "/b/tman"));

    private static HubStepGuardRpcHandler Rpc(Dictionary<string, string>? environ = null) => new(
        lookup: Table(
            new ProcInfo(100, 1, "dotnet", []),
            new ProcInfo(200, 100, "bash", []),
            new ProcInfo(300, 200, "codex", []),
            new ProcInfo(400, 300, "bctl", ["guard", "run", "go"]),
            new ProcInfo(450, 200, "bctl", ["guard", "run", "go"])),
        environ: _ => environ ?? new Dictionary<string, string>(),
        config: () => Hub,
        daemonPid: 100);

    [Fact]
    public void The_rpc_refuses_an_agents_heavy_step_with_the_refused_exit_code()
    {
        var json = AnswerJson(Rpc(), "go", ["test", "./..."], 400);
        Assert.Contains("\"action\":\"refuse\"", json);
        Assert.Contains("\"exitCode\":126", json);
        Assert.Contains("\"exec\":null", json);
    }

    [Fact]
    public void The_rpc_runs_the_users_step_and_an_overridden_agent_step_as_they_are()
    {
        Assert.Contains("\"action\":\"run\"", AnswerJson(Rpc(), "go", ["test", "./..."], 450));
        var over = AnswerJson(Rpc(new Dictionary<string, string> { ["FLEET_HUB_OK"] = "1" }), "go", ["test", "./..."], 400);
        Assert.Contains("\"action\":\"run\"", over);
        Assert.Contains("\"exec\":[\"/b/go\",\"test\",\"./...\"]", over);
    }

    [Fact]
    public void The_rpc_caps_the_bare_tool_and_an_older_bctls_request_without_one_the_real()
    {
        string Exec(string? bare) => System.Text.Json.JsonSerializer.Serialize(Rpc().Answer("go", Shim, ["vet", "."], 400, "/b/tman", bare));
        Assert.Contains($"\"--\",\"{Go}\",\"vet\",\".\"]", Exec(Go));
        Assert.Contains($"\"--\",\"{Shim}\",\"vet\",\".\"]", Exec(null));
    }

    private static string[] Split(string args) => args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
