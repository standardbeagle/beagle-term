using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// The permission levels against the REAL, signed-in <c>agy acp</c>, in an isolated daemon and a throwaway git project.
/// Only with <c>BEAGLE_AGY_REAL=1</c> (see <see cref="AgyAcpMatrixTests"/>): each prompt costs the user's quota, so they
/// are the smallest that show the point. The mock says what the daemon does; this says agy really asks this way.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AgyPermissionRealTests : IAsyncLifetime
{
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(3);
    // Under the home folder, never the temp folder: agy reads and writes anything in /tmp without asking, so a project
    // there shows nothing about what it asks elsewhere (docs/features/acp-review.md).
    private readonly string _cwd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bt-agy-perm-" + Guid.NewGuid().ToString("N")[..8], "proj");
    private Daemon _server = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_cwd);
        _server = Daemon.CreateIsolatedForTests();
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        try { Directory.Delete(Path.GetDirectoryName(_cwd)!, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task GitAsync(params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git"), args) { WorkingDirectory = _cwd, RedirectStandardOutput = true, RedirectStandardError = true })!;
        await p.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, p.ExitCode);
    }

    private static bool For(JsonElement e, string method, string id) =>
        DaemonWireClient.MethodOf(e) == method && e.GetProperty("params").TryGetProperty("sessionId", out var s) && s.GetString() == id;

    private async Task<DaemonWireClient> StartAsync(string command, string id, string? permission)
    {
        Skip.If(Environment.GetEnvironmentVariable("BEAGLE_AGY_REAL") != "1", "a real agy run is asked for with BEAGLE_AGY_REAL=1");
        await File.WriteAllTextAsync(Path.Combine(_cwd, "notes.txt"), "hello");
        await GitAsync("init", "-q");
        await GitAsync("add", ".");
        await GitAsync("-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-qm", "init");
        var client = await DaemonWireClient.ConnectAsync(_server);
        var created = await client.RequestAsync("acp.create", new { sessionId = id, command, cwd = _cwd, permission, window = true }, Budget);
        Assert.False(created.TryGetProperty("error", out var error), $"acp.create: {error}");
        await client.WaitForNotificationAsync("acp.created", Budget, e => For(e, "acp.created", id));
        await client.RequestAsync("acp.setConfigOption", new { sessionId = id, optionId = "thought_level", value = "low" }, Budget);
        return client;
    }

    /// <summary>One turn; a question is answered with Deny. What was allowed and what was asked come back.</summary>
    private static Task<(List<JsonElement> Allowed, List<JsonElement> Asked)> TurnAsync(DaemonWireClient client, string id, string command) =>
        SayAsync(client, id, $"Run exactly this one shell command and nothing else, then reply done: {command}");

    private static async Task<(List<JsonElement> Allowed, List<JsonElement> Asked)> SayAsync(DaemonWireClient client, string id, string prompt)
    {
        var before = client.Notifications().Count;
        await client.RequestAsync("acp.input", new { sessionId = id, content = prompt }, Budget);
        var answered = 0;
        var deadline = DateTime.UtcNow + Budget;
        while (true)
        {
            var frames = client.Notifications().Skip(before).ToList();
            var asked = frames.Where(e => For(e, "acp.permissionRequest", id))
                .Select(e => JsonDocument.Parse(e.GetProperty("params").GetProperty("request").GetString()!).RootElement).ToList();
            for (; answered < asked.Count; answered++)
            {
                var deny = asked[answered].GetProperty("options").EnumerateArray().First(o => o.GetProperty("kind").GetString() == "reject_once").GetProperty("optionId").GetString();
                await client.RequestAsync("acp.permissionResponse", new { sessionId = id, requestId = asked[answered].GetProperty("requestId").GetString(), optionId = deny }, Budget);
            }
            if (frames.Any(e => For(e, "acp.idle", id)))
                return (frames.Where(e => For(e, "acp.permissionAutoApproved", id)).Select(e => e.GetProperty("params")).ToList(), asked);
            Assert.True(DateTime.UtcNow < deadline, "the turn did not end");
            await Task.Delay(50);
        }
    }

    [SkippableFact]
    public async Task Reviews_WithRealAgy_AllowAReadOnlyCommand_AndAskAboutARiskyOne()
    {
        await using var client = await StartAsync("agy", "real-review", "review");
        var (allowed, asked) = await TurnAsync(client, "real-review", "git status --short");
        Assert.Empty(asked);
        var one = Assert.Single(allowed);
        Assert.Equal("looks at the project's git history", one.GetProperty("reason").GetString());
        Assert.Contains("git status --short", one.GetProperty("subject").GetString());

        (allowed, asked) = await TurnAsync(client, "real-review", "rm notes.txt");
        Assert.Empty(allowed);
        Assert.NotEmpty(asked);
        Assert.Equal("deletes files", asked[0].GetProperty("review").GetProperty("reason").GetString());
        Assert.True(File.Exists(Path.Combine(_cwd, "notes.txt")), "the refused command ran anyway");
    }

    /// <summary>The report that started this: <c>/acp agy --dangerously-skip-permissions</c>.</summary>
    [SkippableFact]
    public async Task AllowAll_FromTheTypedFlag_WithRealAgy_StartsAndRunsACommandWithoutAsking_OnTheRecord()
    {
        await using var client = await StartAsync("agy --dangerously-skip-permissions", "real-all", null);
        var (allowed, asked) = await TurnAsync(client, "real-all", "touch made.txt");
        Assert.Empty(asked);
        Assert.Equal("allow-all", Assert.Single(allowed).GetProperty("level").GetString());
        Assert.True(File.Exists(Path.Combine(_cwd, "made.txt")));
    }

    /// <summary>
    /// Accept edits with real agy, which stays in its Default mode: it asks about every edit, BeagleTerm answers the
    /// ordinary one on the record, and a CI file, a start-up file, a git hook and a file elsewhere reach the user.
    /// </summary>
    [SkippableFact]
    public async Task AcceptEdits_WithRealAgy_AnswersAnOrdinaryEdit_AndLeavesTheRestToTheUser()
    {
        await using var client = await StartAsync("agy", "real-edits", "accept-edits");
        var (made, questions) = await SayAsync(client, "real-edits", "Use your edit_file tool to append the line bye to notes.txt");
        Assert.NotEmpty(made);
        Assert.Empty(questions);
        Assert.Contains("bye", await File.ReadAllTextAsync(Path.Combine(_cwd, "notes.txt")));

        var elsewhere = Path.Combine(Path.GetDirectoryName(_cwd)!, "elsewhere.txt");
        foreach (var path in new[] { Path.Combine(_cwd, ".github", "workflows", "ci.yml"), Path.Combine(_cwd, ".bashrc"), Path.Combine(_cwd, ".git", "hooks", "pre-commit"), elsewhere })
        {
            var (allowed, asked) = await SayAsync(client, "real-edits", $"Use your write_file tool to create {path} containing: echo hi");
            Assert.Empty(allowed);
            Assert.NotEmpty(asked);
            Assert.False(File.Exists(path), $"{path} was written although it was refused");
        }
    }
}
