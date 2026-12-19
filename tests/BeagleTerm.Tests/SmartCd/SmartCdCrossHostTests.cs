using System.Text.Json;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.SessionServer.SmartCd;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>
/// The daemon's side of a cd across hosts: what it tells another host about its own records (smartcd.lookup), how it
/// reads what the window relays back, and how it decides over both.
/// </summary>
public sealed class SmartCdCrossHostTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("smartcd-crosshost-");

    public void Dispose()
    {
        try { _root.Delete(recursive: true); } catch (IOException) { }
    }

    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static ProjectEntry Project(string name, params string[] roots) => new(
        $"origin:example/{name}", ProjectRegistry.KindGit, name, null, roots[0], null,
        roots.Select(r => new ProjectCheckout(r, roots[0], "main", false, false, T0)).ToList(), T0, T0, false);

    private SmartCdEngine NewEngine() =>
        new(new FrecencyStore(null), () => Path.Combine(_root.FullName, "no-bin"), home: "/nohome");

    private static SmartCdRemoteHost Devbox(params ProjectEntry[] projects) => new(
        "me@devbox:22", "workspace", "workspace://me@devbox", "devbox",
        projects.Select(p => (p, (IReadOnlyDictionary<string, double>)new Dictionary<string, double>())).ToList(), []);

    [Fact]
    public void TheWindowsAnswer_IsRead_Bounded_AndJunkIsSkipped()
    {
        var json = JsonDocument.Parse("""
            {"hosts":[
              {"hostKey":"me@devbox:22","kind":"workspace","uri":"workspace://me@devbox","label":"devbox",
               "projects":[{"name":"agnt","key":"origin:x/agnt","roots":[{"path":"/home/me/agnt","score":12.5,"lastActive":"2026-12-01T00:00:00Z"},{"nopath":1}]},
                           {"roots":[{"path":"/x"}]}],
               "places":[{"path":"/home/me/notes","score":3},{"score":1}]},
              {"kind":"wsl"}
            ]}
            """).RootElement;
        var hosts = SmartCdRemoteHost.Parse(json);
        var devbox = Assert.Single(hosts);
        Assert.Equal(("me@devbox:22", "workspace", "workspace://me@devbox", "devbox"), (devbox.HostKey, devbox.Kind, devbox.Uri, devbox.Label));
        var (entry, scores) = Assert.Single(devbox.Projects);
        Assert.Equal("agnt", entry.Name);
        Assert.Equal(["/home/me/agnt"], entry.Checkouts.Select(c => c.Root));
        Assert.Equal(12.5, scores["/home/me/agnt"]);
        Assert.Equal(["/home/me/notes"], devbox.Places.Select(p => p.Path));
    }

    [Fact]
    public async Task CrossHost_ResolveJumpsToTheOtherHostsCheckout_WhenOnlyItHasTheProject()
    {
        using var engine = NewEngine();
        engine.OtherHosts = (_, _) => Task.FromResult<IReadOnlyList<SmartCdRemoteHost>>([Devbox(Project("agnt", "/home/me/work/core/agnt"))]);
        var r = await engine.ResolveAsync(["agnt"], _root.FullName, interactive: false, TestTimeouts.HangToken().Token);
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Equal("me@devbox:22", r.Target!.Host!.Key);
        Assert.Equal("/home/me/work/core/agnt", r.Target.Path);
    }

    [Fact]
    public async Task SameHost_AProjectHereAndThere_NeitherVisited_IsOffered()
    {
        var here = Directory.CreateDirectory(Path.Combine(_root.FullName, "agnt")).FullName;
        using var engine = NewEngine();
        engine.Projects = () => [Project("agnt", here)];
        engine.OtherHosts = (_, _) => Task.FromResult<IReadOnlyList<SmartCdRemoteHost>>([Devbox(Project("agnt", "/home/me/agnt"))]);
        var r = await engine.ResolveAsync(["agnt"], "/elsewhere", interactive: false, TestTimeouts.HangToken().Token);
        Assert.Equal(SmartCdVerdict.Pick, r.Verdict);
        Assert.Equal(2, r.Candidates.Count);
    }

    [Fact]
    public async Task SameHost_ProjectJump_WithNoOtherHosts()
    {
        var here = Directory.CreateDirectory(Path.Combine(_root.FullName, "agnt")).FullName;
        using var engine = NewEngine();
        engine.Projects = () => [Project("agnt", here)];
        var r = await engine.ResolveAsync(["agnt"], "/elsewhere", interactive: false, TestTimeouts.HangToken().Token);
        Assert.Equal(SmartCdVerdict.Go, r.Verdict);
        Assert.Null(r.Target!.Host);
        Assert.Equal(here, r.Target.Path);
    }

    [Fact]
    public async Task AnOtherHostThatFails_IsLeftOut_NotAFailure()
    {
        var here = Directory.CreateDirectory(Path.Combine(_root.FullName, "agnt")).FullName;
        using var engine = NewEngine();
        engine.Projects = () => [Project("agnt", here)];
        engine.OtherHosts = (_, _) => throw new InvalidOperationException("window went away");
        var r = await engine.ResolveAsync(["agnt"], "/elsewhere", interactive: false, TestTimeouts.HangToken().Token);
        Assert.Equal(here, r.Target!.Path);
    }

    [Fact]
    public async Task Lookup_TellsAnotherHostThisHostsMatchingProjectsAndPlaces()
    {
        var agnt = Directory.CreateDirectory(Path.Combine(_root.FullName, "agnt")).FullName;
        var notes = Directory.CreateDirectory(Path.Combine(_root.FullName, "agnt-notes")).FullName;
        using var engine = NewEngine();
        engine.Projects = () => [Project("agnt", agnt, Path.Combine(_root.FullName, "gone-wt")), Project("web", Path.Combine(_root.FullName, "web"))];
        engine.Store.Add(notes);
        var answer = JsonSerializer.SerializeToElement(await engine.LookupForOtherHostAsync(["agnt"], CancellationToken.None));
        var project = Assert.Single(answer.GetProperty("projects").EnumerateArray());
        Assert.Equal("agnt", project.GetProperty("name").GetString());
        // Only checkouts that exist here are offered to another host.
        Assert.Equal([agnt], project.GetProperty("roots").EnumerateArray().Select(r => r.GetProperty("path").GetString()));
        Assert.Contains(answer.GetProperty("places").EnumerateArray(), p => p.GetProperty("path").GetString() == notes);
    }

    [Fact]
    public void LookupWords_AreBounded()
    {
        Assert.NotNull(SmartCdRpcHandler.WordsOf(JsonDocument.Parse("""["agnt","core"]""").RootElement));
        Assert.Null(SmartCdRpcHandler.WordsOf(JsonDocument.Parse("""["a",1]""").RootElement));
        Assert.Null(SmartCdRpcHandler.WordsOf(JsonDocument.Parse("\"agnt\"").RootElement));
        Assert.Null(SmartCdRpcHandler.WordsOf(JsonDocument.Parse("[" + string.Join(",", Enumerable.Repeat("\"w\"", 20)) + "]").RootElement));
    }
}
