using System.Text;
using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// A terminal started as an agent does not get the <c>auto</c> secrets (docs/design/secrets/SPEC.md §5.3; model
/// <c>secret-agent-terminal</c>).
/// </summary>
public class AgentSecretsTests
{
    [Theory]
    [InlineData("claude", "claude")]
    [InlineData("claude --resume x", "claude")]
    [InlineData("pi", "pi")]
    [InlineData("npx", "pi", "@earendil-works/pi-coding-agent@latest")]
    [InlineData("npx", "amp", "-y", "@ampcode/cli")]
    [InlineData("npx", "atomic", "@bastani/atomic")]
    [InlineData("/home/u/.local/bin/claude", "claude", "-p", "hi")]
    [InlineData(@"C:\Users\u\.local\bin\claude.exe", "claude")]
    [InlineData("node", "codex", "/usr/lib/node_modules/@openai/codex/bin/codex.js")]
    [InlineData("env", "claude", "-u", "FOO", "BAR=1", "claude")]
    [InlineData("nice", "codex", "-n", "5", "codex")]
    [InlineData("bctl", "claude", "secret", "run", "ZAI_AUTH_TOKEN", "--", "env", "A=1", "claude")]
    [InlineData("bash", "claude", "-lc", "cd /src && FOO=1 claude --resume x; exec bash")]
    [InlineData("pwsh", "agy", "-NoLogo", "-Command", "agy")]
    [InlineData("cmd.exe", "claude", "/c", "claude")]
    [InlineData("tman", "claude", "run", "--label", "kind=agent", "--label", "owner=beagleterm", "--", "env", "A=1", "claude", "-p", "x")]
    [InlineData("tman", "claude", "run", "--queue", "agents", "--", "bctl", "secret", "run", "K", "--", "claude")]
    [InlineData("timeout", "claude", "-s", "KILL", "30m", "claude")]
    [InlineData("stdbuf", "codex", "-o", "L", "codex")]
    [InlineData("env", "claude", "-i", "claude")]
    [InlineData("bash", "claude", "-c", "exec -a x claude")]
    [InlineData("bash", "claude", "-c", "env A='x y' claude")]
    [InlineData("bash", "claude", "-c", "echo \"$(claude -p x)\"")]
    [InlineData("bash", "claude", "-c", "# don't stop\nclaude")]
    [InlineData(@"cmd /c ""C:\Program Files\nodejs\claude.cmd""", "claude")]
    [InlineData("cmd.exe", "claude", "/d", "/c", @"""C:\Program Files\nodejs\claude.cmd"" --resume x")]
    [InlineData("powershell", "claude", "-exec", "bypass", "-Command", "claude")]
    [InlineData("pwsh", "claude", "-NoProfile", "-File", @"C:\npm\claude.ps1")]
    [InlineData("pwsh", "claude", "-c", @"& 'C:\Program Files\nodejs\claude.cmd'")]
    [InlineData("npx", "claude", "-y", "@anthropic-ai/claude-code@latest")]
    [InlineData("npx", "gemini", "@google/gemini-cli")]
    [InlineData("pnpm", "codex", "dlx", "@openai/codex")]
    [InlineData("node", "claude", "/usr/lib/node_modules/@anthropic-ai/claude-code/cli.js")]
    [InlineData("tman", null, "run", "--label", "agent=claude", "--", "npm", "test")]
    [InlineData("tman", null, "test")]
    [InlineData("npm", null, "run", "build")]
    [InlineData("npx", null)]
    [InlineData("powershell", null, "-exec", "bypass", "-File", "build.ps1")]
    [InlineData("pwsh", null, "-")]
    [InlineData("timeout", null, "-s")]
    [InlineData("bash", null)]
    [InlineData("bash", null, "-c", "echo claude")]
    [InlineData("bash", null, "claude.sh")]
    [InlineData("vim", null, "claude.md")]
    [InlineData("git", null, "log", "--author", "claude")]
    [InlineData("bctl", null, "secret", "list")]
    [InlineData("bctl", null, "secret", "run", "KEY", "--")]
    [InlineData("env", null, "FOO=1")]
    [InlineData("", null)]
    public void AgentStart_ReadsWhatTheCommandStarts(string command, string? agent, params string[] args) =>
        Assert.Equal(agent, AgentStart.Agent(command, args));

    [Fact]
    public void TheVault_KeepsAutoAgents_InWordsAnOlderBeagleTermReads()
    {
        using var temp = TestTempDir.Create("agent-vault");
        var dir = temp.File("vault");
        var vault = SecretVault.Open(dir, new OwnerOnlyFileKeyProtector());
        vault.Put("K", "value-k-1234567", delivery: SecretDelivery.AutoAgents);
        var file = string.Concat(Directory.GetFiles(dir, "*.json").Select(File.ReadAllText));
        Assert.Contains("\"agents\"", file);
        Assert.DoesNotContain(SecretDelivery.AutoAgents, file);
        Assert.Equal(SecretDelivery.AutoAgents, Assert.Single(SecretVault.Open(dir, new OwnerOnlyFileKeyProtector()).List()).Delivery);
    }

    private static SecretLeaseCache Held()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([
            new SecretLease("PLAIN", [], "value-plain-1234", SecretDelivery.Auto, DateTimeOffset.MaxValue),
            new SecretLease("ALLOWED", [], "value-allowed-1234", SecretDelivery.AutoAgents, DateTimeOffset.MaxValue),
            new SecretLease("ASKED", [], "value-asked-1234", SecretDelivery.OnRequest, DateTimeOffset.MaxValue),
        ], replace: true);
        return cache;
    }

    [Fact]
    public void AnAgentsTerminal_GetsOnlyWhatAgentsMayHave_AndSaysWhatIsMissing()
    {
        var cache = Held();
        IEnumerable<string> Given(bool agent) => PtyEnvironment.Build(80, 24, parent: new Dictionary<string, string>(), toolDir: "", secrets: cache, agent: agent)
            .Keys.Intersect(["PLAIN", "ALLOWED", "ASKED"]).Order();

        Assert.Equal(["ALLOWED", "PLAIN"], Given(agent: false));
        Assert.Equal(["ALLOWED"], Given(agent: true));
        Assert.Equal(["ALLOWED", "PLAIN"], SecretUsage.AutoNamesNow(cache));
        Assert.Equal(["ALLOWED"], SecretUsage.AutoNamesNow(cache, agent: true));
        Assert.Equal(["PLAIN"], SecretUsage.WithheldNamesNow(cache));
    }

    [Theory]
    [InlineData(true, SecretDelivery.AutoAgents)]
    [InlineData(false, SecretDelivery.Auto)]
    [InlineData(null, SecretDelivery.Auto)]
    public async Task ALease_SaysAgentsBesideAuto_SoAnOlderHostStillTakesIt(bool? agents, string held)
    {
        var cache = new SecretLeaseCache();
        var host = new SecretRpcHandler(null, cache);
        var lease = new Dictionary<string, object?> { ["name"] = "K", ["value"] = "value-k-1234567", ["delivery"] = "auto" };
        if (agents is not null) lease["agents"] = agents;
        using var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        await host.HandleAsync("secret.lease", client, new JsonRpcRequest(1, "secret.lease",
            JsonSerializer.SerializeToElement(new { leases = new[] { lease }, replace = true })), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
        Assert.Equal(held, Assert.Single(cache.Snapshot()).Delivery);
        Assert.Equal(("auto", (bool?)true), SecretDelivery.ToWire(SecretDelivery.AutoAgents));
        Assert.Equal(("on-request", (bool?)null), SecretDelivery.ToWire(SecretDelivery.OnRequest));
    }
}
