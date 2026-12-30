using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.AiUsage;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// An agent on another Claude account does not stand at the first-run page or the trust question where the user has answered both in
/// their normal Claude, and does not start where they have not.
/// </summary>
public sealed class ClaudeAccountSetupTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("claude-account");
    private readonly string _account, _project;
    private string Config => Path.Combine(_account, ".claude.json");
    private string Normal => Path.Combine(_dir.Path, "normal.json");

    public ClaudeAccountSetupTests()
    {
        _account = Directory.CreateDirectory(Path.Combine(_dir.Path, "account")).FullName;
        _project = BeagleTerm.SessionServer.Capabilities.ClaudeAccounts.ClaudeHost.RealPath(Directory.CreateDirectory(Path.Combine(_dir.Path, "project")).FullName);
        WriteNormal();
    }

    public void Dispose() => _dir.Dispose();

    private static string Key(string folder) => folder.Replace('\\', '/');

    private void WriteNormal(bool onboarded = true, string? trusted = null, bool trust = true) => File.WriteAllText(Normal, new JsonObject
    {
        ["hasCompletedOnboarding"] = onboarded,
        ["secretish"] = "stays here",
        ["projects"] = new JsonObject { [Key(trusted ?? _project)] = new JsonObject { ["hasTrustDialogAccepted"] = trust, ["lastCost"] = 1 } },
    }.ToJsonString());

    private Task<ClaudeAccountSetup.Problem?> Prepare(bool own = false, string? folder = null, TimeSpan? wait = null) =>
        ClaudeAccountSetup.PrepareAsync(Config, Normal, folder ?? _project, own, CancellationToken.None, wait);

    private JsonNode Now => JsonNode.Parse(File.ReadAllText(Config))!;
    private bool Trusted(string folder) => Now["projects"]?[Key(folder)]?["hasTrustDialogAccepted"]?.GetValue<bool>() == true;

    /// <summary>The start itself, with a claude that only notes what its account says as it begins.</summary>
    [Fact]
    public async Task An_account_without_the_flag_is_ready_before_claude_starts()
    {
        File.WriteAllText(Config, """{"oauthAccount":{"id":"a"},"big":12345678901234567890,"projects":{"/w/other":{"lastCost":0.50}}}""");
        string? atStart = null;
        var result = await StartAsync(() => atStart = File.ReadAllText(Config));

        Assert.NotNull(atStart);
        var expected = JsonNode.Parse("""{"oauthAccount":{"id":"a"},"big":12345678901234567890,"projects":{"/w/other":{"lastCost":0.50}}}""")!;
        expected["projects"]![Key(_project)] = new JsonObject { ["hasTrustDialogAccepted"] = true };
        expected["hasCompletedOnboarding"] = true;
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(atStart!)), atStart);
        Assert.StartsWith("spawn-failed", result.Reason);
    }

    [Theory]
    [InlineData(false, true, "first-run")]
    [InlineData(true, false, "trust")]
    public async Task Nothing_starts_where_the_user_has_not_done_it_in_their_normal_claude(bool onboarded, bool trust, string says)
    {
        WriteNormal(onboarded, trust: trust);
        File.WriteAllText(Config, "{}");
        var started = false;
        var result = await StartAsync(() => started = true);
        Assert.False(started);
        Assert.True(result.Final);
        Assert.StartsWith("account-not-ready: ", result.Reason);
        Assert.Contains(says, result.Reason);
        Assert.Equal("{}", File.ReadAllText(Config));
    }

    /// <summary>An item that settles a branch works in the worktree another agent had, on whichever account that one was.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task The_worktree_of_a_branch_it_settles_is_trusted_when_it_was_made_here(bool made, bool starts)
    {
        var tree = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_project)!, ".worktrees", "project-" + (made ? "bl-1" : "mine"))).FullName;
        var started = false;
        var result = await StartAsync(() => started = true, tree, new BacklogSettles("bl/1", "c"));
        Assert.Equal(starts, started);
        Assert.Equal(starts, !result.Reason!.StartsWith("account-not-ready"));
    }

    /// <summary>The user's own folder, named through a link: Claude has it under where it really is.</summary>
    [Fact]
    public async Task A_folder_behind_a_link_is_the_folder_it_leads_to()
    {
        if (OperatingSystem.IsWindows()) return; // a link needs a right there
        var link = Path.Combine(_dir.Path, "link");
        Directory.CreateSymbolicLink(link, _project);
        Assert.Null(await Prepare(folder: link));
        Assert.True(Trusted(_project));
    }

    [Fact]
    public async Task No_file_is_made_where_nothing_starts()
    {
        WriteNormal(onboarded: false);
        Assert.NotNull(await Prepare());
        Assert.Empty(Directory.GetFileSystemEntries(_account));
    }

    private async Task<BacklogStartResult> StartAsync(Action starts, string? cwd = null, BacklogSettles? settles = null)
    {
        var processes = new ProcessRpcHandler(new(), new ConcurrentDictionary<string, ServerClient>())
        {
            NormalClaudeConfigFile = Normal,
            CheckoutOf = _ => _project,
            AgentAccounts = new(new AiUsageCli(_ => "/x/ai-usage", (_, _) => Task.FromResult<HostToolOutput?>(
                new(JsonSerializer.Serialize(new { accounts = new[] { new { id = "a" } }, pick = "a", launch = _account }), 0)))),
            SpawnBacklogOverride = (_, _, _, _, _) => { starts(); throw new IOException("enough"); },
        };
        var item = new BacklogItem { Id = "bl_1", Project = "a", ProjectName = "a", Title = "t", Prompt = "do it", Agent = "claude", ProcessId = "p-bl", Settles = settles };
        return await processes.StartBacklogItemAsync(item, "a: t", cwd ?? _project, CancellationToken.None);
    }

    [Fact]
    public async Task The_file_is_the_owners_alone_made_new_or_not()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Null(await Prepare());
        Assert.True(Trusted(_project));
        Assert.Equal(owner, File.GetUnixFileMode(Config));

        File.WriteAllText(Config, "{}");
        File.SetUnixFileMode(Config, owner | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Assert.Null(await Prepare());
        Assert.Equal(owner, File.GetUnixFileMode(Config));
        Assert.Equal([Config], Directory.GetFileSystemEntries(_account));
    }

    [Fact]
    public async Task A_worktree_made_here_is_trusted_although_the_user_was_never_asked_about_it()
    {
        var own = _project + "-worktree";
        Assert.Null(await Prepare(own: true, folder: own));
        Assert.True(Trusted(own));
        Assert.False(Trusted(_project));
    }

    /// <summary>As Claude has it (2.1.358): a trusted folder covers what is in it.</summary>
    [Fact]
    public async Task Trust_in_a_folder_above_counts_and_in_one_beside_it_does_not()
    {
        var below = Path.Combine(_project, "src", "app");
        Assert.Null(await Prepare(folder: below));
        Assert.True(Trusted(below));
        Assert.NotNull(await Prepare(folder: _project + "2"));
        Assert.False(Trusted(_project + "2"));
    }

    [Fact]
    public async Task What_the_account_says_itself_needs_nothing_from_the_normal_one()
    {
        File.Delete(Normal);
        var before = new JsonObject
        {
            ["hasCompletedOnboarding"] = true, ["projects"] = new JsonObject { [Key(_project)] = new JsonObject { ["hasTrustDialogAccepted"] = true } },
        }.ToJsonString();
        File.WriteAllText(Config, before);
        Directory.CreateDirectory(Config + ".lock"); // not even its lock
        Assert.Null(await Prepare(wait: TimeSpan.Zero));
        Assert.Equal(before, File.ReadAllText(Config));
    }

    [Fact]
    public async Task A_locked_file_is_tried_again_and_one_that_is_not_understood_or_a_missing_folder_is_not()
    {
        File.WriteAllText(Config, "{}");
        Directory.CreateDirectory(Config + ".lock");
        Assert.False((await Prepare(wait: TimeSpan.Zero))!.Final);
        Directory.Delete(Config + ".lock");

        File.WriteAllText(Config, """{"projects":[1]}""");
        Assert.True((await Prepare())!.Final);
        Assert.Equal("""{"projects":[1]}""", File.ReadAllText(Config));

        Directory.Delete(_account, recursive: true);
        Assert.True((await Prepare())!.Final);
        Assert.False(Directory.Exists(_account));
    }
}
