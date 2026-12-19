using System.Text.Json;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Review;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// <c>/acp agy</c> at Accept edits, through the daemon, against the fake agy (Fixtures/fake-agy-acp.js), which as the
/// real one writes CI files and <c>.bashrc</c> unasked in its own accept-edits mode and asks in its Default mode.
/// BeagleTerm keeps it in Default and answers ordinary edits; what runs by itself reaches the user and is not written
/// until they say so. The fake is started under the name <c>agy</c>, because the name is what makes it agy.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AgyAcceptEditsTests : IAsyncLifetime
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;
    private readonly ReviewProject _project = new();
    private Daemon _server = null!;
    private string? _agy;

    public async Task InitializeAsync()
    {
        _agy = FakeAgy();
        _server = Daemon.CreateIsolatedForTests();
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _project.Dispose();
    }

    /// <summary>A program called agy that is the fake, keeping its conversations in this test's folder. Null without node.</summary>
    private string? FakeAgy()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "fake-agy-acp.js"));
        var node = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(d => File.Exists(Path.Combine(d, "node")) || File.Exists(Path.Combine(d, "node.exe")));
        if (!node || !File.Exists(script) || _project.Base.Contains(' ')) return null;
        var bin = Directory.CreateDirectory(Path.Combine(_project.Base, "bin")).FullName;
        var home = Path.Combine(_project.Base, "agy-home");
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(bin, "agy.cmd");
            File.WriteAllText(cmd, $"@echo off\r\nset \"FAKE_AGY_HOME={home}\"\r\nnode \"{script}\" %*\r\n");
            return cmd;
        }
        var sh = Path.Combine(bin, "agy");
        File.WriteAllText(sh, $"#!/bin/sh\nFAKE_AGY_HOME='{home}' exec node '{script}' \"$@\"\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    private static bool For(JsonElement e, string method, string id) =>
        DaemonWireClient.MethodOf(e) == method && e.GetProperty("params").TryGetProperty("sessionId", out var s) && s.GetString() == id;

    private static JsonElement Ok(JsonElement reply)
    {
        Assert.False(reply.TryGetProperty("error", out var error), error.ToString());
        return reply;
    }

    private async Task<DaemonWireClient> StartAsync(string id, string permission, string? resume = null)
    {
        var client = await DaemonWireClient.ConnectAsync(_server);
        Ok(await client.RequestAsync("acp.create", new { sessionId = id, command = _agy, cwd = _project.Root, permission, resumeAgentSessionId = resume, window = true }, Budget));
        var created = await client.WaitForNotificationAsync("acp.created", Budget, e => For(e, "acp.created", id));
        // A load ends with an idle of its own, which must not be read as the next turn's.
        if (resume is not null)
        {
            Assert.True(created.GetProperty("params").GetProperty("contextRestored").GetBoolean());
            await client.WaitForNotificationAsync("acp.idle", Budget, e => For(e, "acp.idle", id));
        }
        return client;
    }

    private sealed record Turn(string Said, int Approved, int Asked);

    /// <summary>One turn; every question is answered with <paramref name="answer"/>.</summary>
    private static async Task<Turn> SayAsync(DaemonWireClient client, string id, string prompt, string answer = "deny")
    {
        var before = client.Notifications().Count;
        Ok(await client.RequestAsync("acp.input", new { sessionId = id, content = prompt }, Budget));
        var answered = 0;
        var deadline = DateTime.UtcNow + Budget;
        while (true)
        {
            var frames = client.Notifications().Skip(before).ToList();
            var asked = frames.Where(e => For(e, "acp.permissionRequest", id)).ToList();
            for (; answered < asked.Count; answered++)
            {
                using var request = JsonDocument.Parse(asked[answered].GetProperty("params").GetProperty("request").GetString()!);
                Ok(await client.RequestAsync("acp.permissionResponse", new { sessionId = id, requestId = request.RootElement.GetProperty("requestId").GetString(), optionId = answer }, Budget));
            }
            if (frames.Any(e => For(e, "acp.idle", id)))
                return new Turn(
                    string.Concat(frames.Where(e => For(e, "acp.delta", id)).Select(e => e.GetProperty("params").GetProperty("content").GetString())),
                    frames.Count(e => For(e, "acp.permissionAutoApproved", id)), asked.Count);
            Assert.True(DateTime.UtcNow < deadline, "the turn did not end");
            await Task.Delay(20);
        }
    }

    private string At(params string[] parts) => Path.Combine([_project.Root, .. parts]);

    private async Task AssertOrdinaryEditsOnlyAsync(DaemonWireClient client, string id)
    {
        Assert.Equal("default", (await SayAsync(client, id, "Which mode are you in?")).Said);
        var ordinary = At("src", "new-" + Guid.NewGuid().ToString("N")[..6] + ".ts");
        Assert.Equal(new Turn("written", 1, 0), await SayAsync(client, id, "Write the file: " + ordinary));
        Assert.True(File.Exists(ordinary));
        foreach (var risky in new[] { At(".github", "workflows", "ci.yml"), At(".bashrc"), At("src", "..", ".profile") })
        {
            Assert.Equal(new Turn("not allowed", 0, 1), await SayAsync(client, id, "Write the file: " + risky));
            Assert.False(File.Exists(risky), risky);
        }
    }

    [SkippableFact]
    public async Task OrdinaryEditsAreAnswered_CiStartUpFilesAndLinksToThemAreAsked()
    {
        Skip.If(_agy is null, "node or a space-free path is unavailable");
        await using var client = await StartAsync("edits", "accept-edits");
        await AssertOrdinaryEditsOnlyAsync(client, "edits");

        // The user says yes: it is written, and the next one is asked again.
        Assert.Equal(new Turn("written", 0, 1), await SayAsync(client, "edits", "Write the file: " + At(".bashrc"), "allow"));
        Assert.True(File.Exists(At(".bashrc")));

        if (!_project.Links) return;
        File.WriteAllText(At(".bashrc"), "mine");
        File.CreateSymbolicLink(At("shell-notes.txt"), At(".bashrc"));
        Assert.Equal(new Turn("not allowed", 0, 1), await SayAsync(client, "edits", "Write the file: " + At("shell-notes.txt")));
        Assert.Equal("mine", File.ReadAllText(At(".bashrc")));
    }

    [SkippableFact]
    public async Task TheLevelChangedInMidChat_TakesEffectAtTheNextEdit()
    {
        Skip.If(_agy is null, "node or a space-free path is unavailable");
        await using var client = await StartAsync("switch", "ask");
        Assert.Equal(new Turn("not allowed", 0, 1), await SayAsync(client, "switch", "Write the file: " + At("src", "a.ts")));

        // Whatever mode the user had put agy in, the level brings it back to the one where it asks.
        Ok(await client.RequestAsync("acp.setConfigOption", new { sessionId = "switch", optionId = "mode", value = "accept-edits" }, Budget));
        Ok(await client.RequestAsync("acp.setPermission", new { sessionId = "switch", level = "accept-edits", window = true }, Budget));
        await AssertOrdinaryEditsOnlyAsync(client, "switch");

        Ok(await client.RequestAsync("acp.setPermission", new { sessionId = "switch", level = "ask", window = true }, Budget));
        Assert.Equal(new Turn("not allowed", 0, 1), await SayAsync(client, "switch", "Write the file: " + At("src", "b.ts")));
    }

    /// <summary>Choosing the level while an edit waits answers that edit by the same rule.</summary>
    [SkippableTheory]
    [InlineData("src/waiting.ts", 1)]
    [InlineData(".github/workflows/waiting.yml", 0)]
    public async Task TheLevelChosenWhileAnEditWaits_AnswersOnlyAnOrdinaryOne(string path, int answered)
    {
        Skip.If(_agy is null, "node or a space-free path is unavailable");
        await using var client = await StartAsync("wait", "ask");
        var target = At(path.Split('/'));
        Ok(await client.RequestAsync("acp.input", new { sessionId = "wait", content = "Write the file: " + target }, Budget));
        await client.WaitForNotificationAsync("acp.permissionRequest", Budget, e => For(e, "acp.permissionRequest", "wait"));
        var set = Ok(await client.RequestAsync("acp.setPermission", new { sessionId = "wait", level = "accept-edits", window = true }, Budget));
        Assert.Equal(answered, set.GetProperty("result").GetProperty("answered").GetInt32());
        if (answered == 0) Ok(await client.RequestAsync("acp.abort", new { sessionId = "wait" }, Budget));
        await client.WaitForNotificationAsync("acp.idle", Budget, e => For(e, "acp.idle", "wait"));
        Assert.Equal(answered == 1, File.Exists(target));
    }

    /// <summary>A chat from before this rule was left in agy's accept-edits mode, and agy resumes a conversation in its mode.</summary>
    [SkippableFact]
    public async Task AResumedChat_IsBroughtBackToTheModeWhereAgyAsks()
    {
        Skip.If(_agy is null, "node or a space-free path is unavailable");
        string conversation;
        await using (var first = await StartAsync("before", "accept-edits"))
        {
            Ok(await first.RequestAsync("acp.setConfigOption", new { sessionId = "before", optionId = "mode", value = "accept-edits" }, Budget));
            // agy really is in the mode that does not ask, or the resume below would prove nothing.
            Assert.Equal(new Turn("written", 0, 0), await SayAsync(first, "before", "Write the file: " + At(".gitlab-ci.yml")));
            var stored = Assert.Single(Directory.GetFiles(Path.Combine(_project.Base, "agy-home"), "*.json"));
            conversation = Path.GetFileNameWithoutExtension(stored);
            Assert.Contains("\"mode\":\"accept-edits\"", File.ReadAllText(stored));
            Ok(await first.RequestAsync("acp.close", new { sessionId = "before" }, Budget));
        }
        await using var client = await StartAsync("after", "accept-edits", conversation);
        await AssertOrdinaryEditsOnlyAsync(client, "after");
    }
}
