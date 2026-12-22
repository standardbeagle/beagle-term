using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.StatusItems;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Addons;

/// <summary>What the Add form offers, and the agents' own registrations.</summary>
public sealed class AddonCatalogTests
{
    [Fact]
    public void Offers_are_the_known_ones_the_described_ones_and_the_users_own_programs_and_nothing_is_run()
    {
        var root = TestTemp.CreateSubdirectory("bt-offers-").FullName;
        var offers = Directory.CreateDirectory(Path.Combine(root, "offers")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
        File.WriteAllText(Path.Combine(offers, "queue.json"), """{"name":"queue","command":"queue","args":["--status"],"about":"What waits"}""");
        File.WriteAllText(Path.Combine(offers, "bad.json"), """{"name":"../x","command":"rm"}""");
        File.WriteAllText(Path.Combine(offers, "broken.json"), "{");
        var ext = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var name in new[] { "queue", "mine" })
        {
            var file = Path.Combine(bin, name + ext);
            File.WriteAllText(file, "x");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        File.WriteAllText(Path.Combine(bin, "notes.txt"), "not a program");

        var list = AddonCatalog.List(offers, [bin], c => c == "queue" ? Path.Combine(bin, "queue" + ext) : null);

        Assert.Equal(["ai-usage", "queue", "mine"], list.Select(o => o.Name));
        Assert.Null(list[0].Path); // known, not installed here: offered all the same, with where to get it
        Assert.NotNull(list[0].Get);
        Assert.Equal(("offer", "What waits"), (list[1].Source, list[1].About));
        Assert.Equal("program", list[2].Source);

        // In the user's own directory but not on the server's PATH: offered by its path, or it would be added and not found.
        File.WriteAllText(Path.Combine(bin, "ai-usage"), "x");
        var usage = AddonCatalog.List(offers, [bin], _ => null)[0];
        Assert.Equal(Path.Combine(bin, "ai-usage"), usage.Command);
    }

    [Fact]
    public async Task An_agents_registration_is_changed_by_bctl_and_read_again_afterwards()
    {
        var ran = new List<string>();
        var setUp = false;
        var agents = new AgentIntegrations("bctl", new FakeTimeProvider(), (_, args, _) =>
        {
            ran.Add(string.Join(' ', args));
            if (args[1] == "setup") setUp = true;
            return Task.FromResult((0, $$"""[{"agent":"codex","title":"Codex","installed":true,"setUp":{{(setUp ? "true" : "false")}}}]""", ""));
        });
        Assert.False((await agents.ListAsync(default))[0].SetUp);
        Assert.Null(await agents.SetAsync("codex", true, default));
        Assert.True((await agents.ListAsync(default))[0].SetUp);
        Assert.Equal("No such agent on this host", await agents.SetAsync("codex --x", true, default));
        Assert.Equal(["agents status --json", "agents setup --agent codex", "agents status --json"], ran);
    }

    [Fact]
    public async Task A_status_command_switched_off_never_runs_and_starts_again_when_switched_on()
    {
        var runs = 0;
        var store = new StatusItemStore();
        using var runner = new StatusCommandRunner(store, new FakeTimeProvider(), (_, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(new StatusCommandResult("ok", "", 0, false, false, false));
        });
        runner.SetOff(new HashSet<string> { "a" });
        runner.Configure("window", [new StatusCommandSpec("a", "A", "a", 30, 10)]);
        Assert.Empty(store.List());
        Assert.Equal("not-found", runner.RunNow("a"));
        Assert.True(Assert.Single(runner.Specs).Off);
        Assert.Equal(0, runs);

        runner.SetOff(new HashSet<string>());
        Assert.Single(store.List());
        Assert.Equal(1, runs);
        runner.SetOff(new HashSet<string> { "a" });
        Assert.Empty(store.List());
        // Its window still holds it: gone with the window, as before.
        runner.Release("window");
        Assert.Empty(runner.Specs);
    }
}
