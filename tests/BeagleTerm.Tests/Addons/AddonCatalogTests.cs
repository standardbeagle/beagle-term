using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Capabilities.UiActions;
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
        File.WriteAllText(Path.Combine(bin, "ai-usage" + ext), "x");
        var usage = AddonCatalog.List(offers, [bin], _ => null)[0];
        Assert.Equal(Path.Combine(bin, "ai-usage" + ext), usage.Command, ignoreCase: OperatingSystem.IsWindows());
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
    public void An_offer_with_a_credential_in_its_command_is_not_offered()
    {
        Assert.Null(AddonCatalog.Parse("""{"name":"feed","command":"feed","args":["--token","hunter2"]}"""));
        Assert.NotNull(AddonCatalog.Parse("""{"name":"feed","command":"feed","args":["--status"]}"""));
    }

    [Fact]
    public async Task A_page_is_never_kept_waiting_by_a_slow_bctl()
    {
        var time = new FakeTimeProvider();
        var answer = new TaskCompletionSource<(int, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var agents = new AgentIntegrations("bctl", time, (_, _, _) => { Interlocked.Increment(ref runs); return answer.Task; });

        var page = agents.ListForPageAsync(default);
        Assert.False(page.IsCompleted);
        time.Advance(AgentIntegrations.PageWait);
        Assert.False((await page.WaitAsync(TestTimeouts.Hang)).Ready);

        // The reading went on, shared by everyone who asks meanwhile, and the next look has it.
        var everyone = agents.ListAsync(default);
        answer.SetResult((0, """[{"agent":"codex","title":"Codex","installed":true,"setUp":true}]""", ""));
        Assert.Single(await everyone.WaitAsync(TestTimeouts.Hang));
        var (list, ready) = await agents.ListForPageAsync(default);
        Assert.True(ready);
        Assert.Equal("codex", Assert.Single(list).Agent);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void An_action_switched_off_leaves_the_menus_and_stays_on_the_page()
    {
        var bundled = new UiAction("ours", "Ours", null, [UiActionRules.TargetPalette], UiActionRules.WhenAny, ["bctl", "x"], UiActionRules.SourceBundled);
        var store = new UiActionStore(new UiActionFiles(TestTemp.CreateSubdirectory("bt-actions-").FullName), [bundled]);
        var spec = new UiActionSpec("lint", "Lint", "Checks a folder", [UiActionRules.TargetFolder], UiActionRules.WhenAny, ["lint"]);
        Assert.Null(store.Register(spec, "t1", "shell", install: true, out _));
        var changed = 0;
        store.Changed = () => changed++;

        store.SetOff(new HashSet<string> { "lint" });
        store.SetOff(new HashSet<string> { "lint" });
        Assert.Equal(1, changed);
        Assert.Equal(["ours"], store.List().Select(a => a.Id));
        Assert.Null(store.Remove("ours", null, userApproved: true, out var hidden));
        Assert.True(hidden);
        Assert.Equal([("Lint", true), ("Ours", true)], store.All().Select(a => (a.Action.Title, a.Off)));

        Assert.True(store.Show("ours"));
        store.SetOff(new HashSet<string>());
        Assert.Equal(["ours", "lint"], store.List().Select(a => a.Id));
        var item = HookedItems.Action(store.All()[0].Action, off: false);
        Assert.Equal(("action:lint", "Folder menus", "shell, allowed by you"), (item.Id, item.Shows[0], item.AddedBy));
        Assert.True(item.Can.Remove);
        Assert.False(HookedItems.Action(bundled, off: false).Can.Remove);
        Assert.True(HookedItems.IsSwitchId(item.Id));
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
