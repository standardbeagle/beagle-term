using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// <c>/acp agy</c> — Google Antigravity's <c>agy acp</c> — end to end through the daemon, one test per scenario of the
/// agy matrix: start, first prompt and streaming, permission (allow and deny), cancel, a long silent turn, model and
/// settings, close, a GUI reload (reattach), and a daemon restart with the conversation resumed by <c>session/load</c>.
///
/// <para>
/// By default the agent is <c>Fixtures/fake-agy-acp.js</c>, a deterministic copy of agy 1.5.30's wire (string request
/// ids, configOptions beside models and modes, a load that replays before it answers, …) — what CI runs. With
/// <c>BEAGLE_AGY_REAL=1</c> the same tests drive the real <c>agy acp</c> on PATH, signed in: the prompts are the
/// smallest that prove each scenario, because each costs the user's quota, and the model is set to the cheapest
/// thinking level first. A real run is never part of the gate.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AgyAcpMatrixTests : IAsyncLifetime
{
    private const string RealEnvVar = "BEAGLE_AGY_REAL";
    private static bool Real => Environment.GetEnvironmentVariable(RealEnvVar) == "1";

    private Daemon _server = null!;
    private Daemon? _successor;
    private readonly string _cwd = Path.Combine(Path.GetTempPath(), "beagle-agy-matrix-" + Guid.NewGuid().ToString("N")[..8]);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_cwd);
        _server = Daemon.CreateIsolatedForTests();
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (_successor is not null) await _successor.DisposeAsync();
        try { Directory.Delete(_cwd, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The agent command, or null (with why) when this machine cannot run it.</summary>
    private static (string? Command, string Why) AgentCommand()
    {
        if (Real)
            return OnPath("agy") ? ("agy acp", "") : (null, "BEAGLE_AGY_REAL=1 but agy is not on PATH");
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "fake-agy-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return (null, "fake-agy-acp.js unavailable");
        return OnPath("node") ? ($"node {script}", "") : (null, "node is not on PATH");
    }

    private static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(d => File.Exists(Path.Combine(d, program)) || File.Exists(Path.Combine(d, program + ".exe")) || File.Exists(Path.Combine(d, program + ".cmd")));

    private static TimeSpan TurnBudget => Real ? TimeSpan.FromMinutes(3) : TestTimeouts.Hang;

    private static string? MethodOf(JsonElement e) => DaemonWireClient.MethodOf(e);

    private static bool For(JsonElement e, string sessionId) =>
        e.TryGetProperty("params", out var p) && p.TryGetProperty("sessionId", out var s) && s.GetString() == sessionId;

    private static string Text(IEnumerable<JsonElement> frames, string sessionId) => string.Concat(frames
        .Where(e => MethodOf(e) == "acp.delta" && For(e, sessionId))
        .Select(e => e.GetProperty("params").GetProperty("content").GetString()));

    private static void Ok(JsonElement reply, string what) =>
        Assert.False(reply.TryGetProperty("error", out var error), $"{what}: {error}");

    /// <summary>Starts a chat and, against the real agent, puts it on its cheapest thinking level.</summary>
    private async Task<(DaemonWireClient Client, string SessionId)> StartAsync(Daemon server, string command, string? sessionId = null)
    {
        var client = await DaemonWireClient.ConnectAsync(server);
        sessionId ??= "agy-" + Guid.NewGuid().ToString("N")[..8];
        var created = await client.RequestAsync("acp.create", new { sessionId, command, cwd = _cwd, correlationId = "c-" + sessionId }, TurnBudget);
        Ok(created, "acp.create");
        await client.WaitForNotificationAsync("acp.created", TurnBudget, e => For(e, sessionId));
        if (Real)
            Ok(await client.RequestAsync("acp.setConfigOption", new { sessionId, optionId = "thought_level", value = "low" }, TurnBudget), "thought_level=low");
        return (client, sessionId);
    }

    private async Task<string> TurnAsync(DaemonWireClient client, string sessionId, string prompt)
    {
        var before = client.Notifications().Count;
        Ok(await client.RequestAsync("acp.input", new { sessionId, content = prompt }, TurnBudget), "acp.input");
        await IdleAfterAsync(client, sessionId, before);
        return Text(client.Notifications().Skip(before), sessionId);
    }

    /// <summary>
    /// Waits for an <c>acp.idle</c> that arrived after notification <paramref name="before"/>: an earlier one (a
    /// replay's, a load's) is not the end of THIS turn.
    /// </summary>
    private static async Task IdleAfterAsync(DaemonWireClient client, string sessionId, int before)
    {
        var deadline = DateTime.UtcNow + TurnBudget;
        while (!client.Notifications().Skip(before).Any(e => MethodOf(e) == "acp.idle" && For(e, sessionId)))
        {
            Assert.True(DateTime.UtcNow < deadline, $"no acp.idle for {sessionId} after the prompt");
            await Task.Delay(25);
        }
    }

    private static string PermissionId(JsonElement request) =>
        JsonDocument.Parse(request.GetProperty("params").GetProperty("request").GetString()!).RootElement.GetProperty("requestId").GetString()!;

    private static string OptionId(JsonElement request, string kindPrefix)
    {
        var req = JsonDocument.Parse(request.GetProperty("params").GetProperty("request").GetString()!).RootElement;
        foreach (var o in req.GetProperty("options").EnumerateArray())
            if ((o.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "").StartsWith(kindPrefix, StringComparison.Ordinal))
                return o.GetProperty("optionId").GetString()!;
        throw new Xunit.Sdk.XunitException($"no '{kindPrefix}' option in {req}");
    }

    private static T GetPrivate<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private static AgentSessionJournal Journal(Daemon server) =>
        GetPrivate<AgentSessionJournal>(GetPrivate<AcpRpcHandler>(server, "_acpHandler"), "_journal");

    // ---- the matrix --------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Start_AnnouncesTheChat_WithAgysModelAndModeOptions()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (client, id) = await StartAsync(_server, command);
        await using var _ = client;
        var options = await client.WaitForNotificationAsync("acp.configOptions", TurnBudget, e => For(e, id));
        var raw = options.GetRawText();
        Assert.Contains("\"model\"", raw);
        Assert.Contains("\"mode\"", raw);
        Assert.Contains("thought_level", raw);
    }

    [SkippableFact]
    public async Task FirstPrompt_StreamsTheAnswer_AndEndsTheTurn()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (client, id) = await StartAsync(_server, command);
        await using var _ = client;
        var said = await TurnAsync(client, id, "Reply with exactly: ok");
        Assert.Contains("ok", said, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableTheory]
    [InlineData("allow")]
    [InlineData("reject")]
    public async Task APermissionPrompt_IsAskedAndItsAnswerIsHonoured(string answer)
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (client, id) = await StartAsync(_server, command);
        await using var _ = client;
        var before = client.Notifications().Count;
        Ok(await client.RequestAsync("acp.input", new { sessionId = id, content = "Run the shell command: echo beagle42. Then reply with its output only." }, TurnBudget), "acp.input");
        var ask = await client.WaitForNotificationAsync("acp.permissionRequest", TurnBudget, e => For(e, id));
        Ok(await client.RequestAsync("acp.permissionResponse", new { sessionId = id, requestId = PermissionId(ask), optionId = OptionId(ask, answer) }), "acp.permissionResponse");
        await IdleAfterAsync(client, id, before);
        var frames = client.Notifications().Skip(before).ToList();
        var tool = frames.LastOrDefault(e => MethodOf(e) == "acp.toolComplete" && For(e, id));
        Assert.True(tool.ValueKind == JsonValueKind.Object, "the tool call's end was reported");
        var status = tool.GetProperty("params").GetProperty("result").GetString();
        if (answer == "allow")
        {
            Assert.Equal("completed", status);
            Assert.Contains("beagle42", Text(frames, id));
        }
        else Assert.Equal("failed", status);
        // The chat takes the next prompt: nothing of the permission is left pending.
        Assert.Contains("ok", await TurnAsync(client, id, "Reply with exactly: ok"), StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task Cancel_EndsAStreamingTurn_AndTheChatTakesTheNextPrompt()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (client, id) = await StartAsync(_server, command);
        await using var _ = client;
        Ok(await client.RequestAsync("acp.input", new { sessionId = id, content = "Count slowly from 1 to 200, one number per line." }, TurnBudget), "acp.input");
        var before = client.Notifications().Count;
        await client.WaitForNotificationAsync("acp.delta", TurnBudget, e => For(e, id));
        Ok(await client.RequestAsync("acp.abort", new { sessionId = id }), "acp.abort");
        await IdleAfterAsync(client, id, before);
        // Cut short: the count never reached its end (both agents take seconds to stream 200 lines).
        Assert.DoesNotContain("\n199\n", Text(client.Notifications().Skip(before), id));
        Assert.Contains("ok", await TurnAsync(client, id, "Reply with exactly: ok"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A tool that runs for a while with nothing on the wire must not be taken for a dead agent.</summary>
    [SkippableFact]
    public async Task ALongSilentTurn_IsWaitedFor_NotFailed()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("BEAGLE_AGY_LONG_SECONDS"), out var s) ? s : 8;
        var (client, id) = await StartAsync(_server, command);
        await using var _ = client;
        var before = client.Notifications().Count;
        Ok(await client.RequestAsync("acp.input", new { sessionId = id, content = $"Run the shell command: sleep {seconds}. Then reply with exactly: done" }, TurnBudget), "acp.input");
        var ask = await client.WaitForNotificationAsync("acp.permissionRequest", TurnBudget, e => For(e, id));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Ok(await client.RequestAsync("acp.permissionResponse", new { sessionId = id, requestId = PermissionId(ask), optionId = OptionId(ask, "allow") }), "acp.permissionResponse");
        await IdleAfterAsync(client, id, before);
        Assert.True(sw.Elapsed >= TimeSpan.FromSeconds(seconds - 1), $"the turn ended after {sw.Elapsed}, before its tool could have");
        Assert.DoesNotContain(client.Notifications().Skip(before), e => MethodOf(e) == "acp.error" && For(e, id));
    }

    [SkippableFact]
    public async Task ModelAndSettings_AreAppliedByTheAgent_AndARefusedValueIsNamed()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (client, id) = await StartAsync(_server, command);
        await using var _ = client;
        Ok(await client.RequestAsync("acp.setConfigOption", new { sessionId = id, optionId = "mode", value = "plan" }), "mode=plan");
        var updated = await client.WaitForNotificationAsync("acp.configOptions", TurnBudget,
            e => For(e, id) && e.GetRawText().Contains("\"plan\"", StringComparison.Ordinal) && CurrentValue(e, "mode") == "plan");
        Assert.Equal("plan", CurrentValue(updated, "mode"));
        var refused = await client.RequestAsync("acp.setConfigOption", new { sessionId = id, optionId = "model", value = "no-such-model" });
        Assert.True(refused.TryGetProperty("error", out var error), "an unknown model is refused");
        Assert.Contains("no-such-model", error.GetProperty("message").GetString());
    }

    private static string? CurrentValue(JsonElement configOptions, string optionId)
    {
        var p = configOptions.GetProperty("params").GetProperty("options");
        foreach (var o in p.EnumerateArray())
            if (o.TryGetProperty("id", out var oid) && oid.GetString() == optionId)
                return o.TryGetProperty("currentValue", out var cv) ? cv.GetString() : null;
        return null;
    }

    [SkippableFact]
    public async Task Close_StopsTheAgent()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (client, id) = await StartAsync(_server, command);
        await using var _ = client;
        var service = GetPrivate<BeagleTerm.Acp.AcpService>(GetPrivate<AcpRpcHandler>(_server, "_acpHandler"), "_acp");
        Assert.True(service.HasSession(id));
        var closed = await client.RequestAsync("acp.close", new { sessionId = id }, TurnBudget);
        Ok(closed, "acp.close");
        Assert.False(service.HasSession(id));
    }

    /// <summary>A GUI reload: the window's connection drops mid-conversation and a new one attaches.</summary>
    [SkippableFact]
    public async Task AReload_Reattaches_ReplaysTheConversation_AndTakesInput()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (first, id) = await StartAsync(_server, command);
        Assert.Contains("heron", await TurnAsync(first, id, "Reply with exactly: heron"), StringComparison.OrdinalIgnoreCase);
        await first.DisposeAsync();
        var journal = Journal(_server);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (journal.OwnerOf(id) is not null && DateTime.UtcNow < deadline) await Task.Delay(25);

        await using var second = await DaemonWireClient.ConnectAsync(_server);
        var list = await second.RequestAsync("acp.list");
        Assert.Contains(id, list.GetRawText());
        Ok(await second.RequestAsync("acp.attach", new { sessionId = id }), "acp.attach");
        await second.WaitForNotificationAsync("acp.attached", TurnBudget, e => For(e, id));
        var frames = string.Join("\n", second.Notifications().Select(e => MethodOf(e)));
        Assert.True(Text(second.Notifications(), id).Contains("heron", StringComparison.OrdinalIgnoreCase),
            $"the reattach replayed the conversation; frames: {frames}");
        Assert.Contains("ok", await TurnAsync(second, id, "Reply with exactly: ok"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A daemon restart (not a live upgrade): the agent dies with the daemon, the chat comes back recovered, and a
    /// Resume (acp.create {resumeAgentSessionId}) loads the conversation so the agent still knows it.
    /// </summary>
    [SkippableFact]
    public async Task ADaemonRestart_Recovers_AndResumeLoadsTheConversation()
    {
        var (command, why) = AgentCommand();
        Skip.If(command is null, why);
        var (client, id) = await StartAsync(_server, command);
        Assert.Contains("pelican", await TurnAsync(client, id, "Reply with exactly: pelican"), StringComparison.OrdinalIgnoreCase);
        Assert.True(Journal(_server).TryGet(id, out var entry));
        var agentSessionId = entry.AgentSessionId;
        Assert.False(string.IsNullOrEmpty(agentSessionId), "the agent's own session id was recorded");
        await client.DisposeAsync();
        await _server.FlushTranscriptsForTestsAsync();
        _server.KeepStateRootOnDisposeForTests = true;
        _successor = Daemon.CreateSuccessorForTests(_server);
        await _server.DisposeAsync();
        await _successor.StartAsync();

        await using var back = await DaemonWireClient.ConnectAsync(_successor);
        var list = await back.RequestAsync("acp.list");
        Assert.Contains(id, list.GetRawText());
        var resumed = await back.RequestAsync("acp.create", new
        {
            sessionId = id, command, cwd = _cwd, resumeAgentSessionId = agentSessionId, correlationId = "resume-" + id,
        }, TurnBudget);
        Ok(resumed, "acp.create {resumeAgentSessionId}");
        var created = await back.WaitForNotificationAsync("acp.created", TurnBudget, e => For(e, id));
        Assert.True(created.GetProperty("params").TryGetProperty("contextRestored", out var restored) && restored.GetBoolean(),
            $"the agent loaded the conversation: {created}");
        // The load ends with an idle of its own (no turn ended, the agent is ready). It is released behind the
        // created and can land after the next prompt's count is taken, where it read as that turn's end.
        await back.WaitForNotificationAsync("acp.idle", TurnBudget, e => For(e, id));
        var answer = await TurnAsync(back, id, "What was the word I asked you to reply with? Reply with just that word.");
        Assert.Contains("pelican", answer, StringComparison.OrdinalIgnoreCase);
    }
}
