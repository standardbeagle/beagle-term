using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// The daemon's half of the /acp permission level, over the wire, against the mock agent: the level a chat starts at
/// (asked for, remembered, typed), who may set Allow all (a window — the desktop or a paired phone — and nobody else),
/// the record of each approval in the chat's journal, and the list the phone reads.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class AcpPermissionRpcTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9146);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private sealed class Conn : IAsyncDisposable
    {
        public required NetworkStream Stream { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }
        public List<JsonElement> Notifications { get; } = [];

        public ValueTask DisposeAsync()
        {
            Writer.Dispose();
            Reader.Dispose();
            Stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Conn> ConnectAsync()
    {
        var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        return new Conn
        {
            Stream = stream,
            Reader = new StreamReader(stream, leaveOpen: true),
            Writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true },
        };
    }

    private static string Cwd => AppContext.BaseDirectory;

    [SkippableFact]
    public async Task AllowAll_FromAClientThatIsNotTheWindow_IsRefused_AtCreateAndAtSet()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        await using var agent = await ConnectAsync();

        var refused = await RequestAsync(agent, "acp.create", new { sessionId = "perm-refused", command, cwd = Cwd, permission = "allow-all" });
        Assert.Equal("user-only", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        // The lower levels are anyone's to ask for.
        var created = await RequestAsync(agent, "acp.create", new { sessionId = "perm-agent", command, cwd = Cwd, permission = "accept-edits" });
        Ok(created);
        var bound = await ReadUntilAsync(agent, "acp.created");
        Assert.Equal("accept-edits", Last(bound, "acp.created").GetProperty("permission").GetString());

        var set = await RequestAsync(agent, "acp.setPermission", new { sessionId = "perm-agent", level = "allow-all" });
        Assert.Equal("user-only", set.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        var invalid = await RequestAsync(agent, "acp.setPermission", new { sessionId = "perm-agent", level = "yolo" });
        Assert.True(invalid.TryGetProperty("error", out _));
    }

    [SkippableFact]
    public async Task TheWindowsAllowAll_ApprovesARequest_AndTheApprovalIsInTheChatsRecord()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        await using var window = await ConnectAsync();

        var created = await RequestAsync(window, "acp.create", new { sessionId = "perm-window", command, cwd = Cwd, permission = "allow-all", window = true });
        Ok(created);
        var bound = Last(await ReadUntilAsync(window, "acp.created"), "acp.created");
        Assert.Equal("allow-all", bound.GetProperty("permission").GetString());
        Assert.Equal("requested", bound.GetProperty("permissionSource").GetString());

        var turn = await RequestAsync(window, "acp.input", new { sessionId = "perm-window", content = "/run" });
        Ok(turn);
        var approved = Last(await ReadUntilAsync(window, "acp.permissionAutoApproved"), "acp.permissionAutoApproved");
        Assert.Equal("execute", approved.GetProperty("toolKind").GetString());
        Assert.Equal("allow-once", approved.GetProperty("optionId").GetString());
        Assert.Equal("allow-all", approved.GetProperty("level").GetString());
        Assert.DoesNotContain(window.Notifications, n => n.GetProperty("method").GetString() == "acp.permissionRequest");

        // The phone (a remote window, which holds no chat) lowers it: the chat's holder hears the new level.
        await using var phone = await ConnectAsync();
        var lowered = await RequestAsync(phone, "acp.setPermission", new { sessionId = "perm-window", level = "ask", window = true, remote = true });
        Ok(lowered);
        Assert.Equal("ask", lowered.GetProperty("result").GetProperty("level").GetString());
        var heard = Last(await ReadUntilAsync(window, "acp.permissionLevel"), "acp.permissionLevel");
        Assert.Equal(("ask", "remote"), (heard.GetProperty("level").GetString(), heard.GetProperty("by").GetString()));

        var list = await RequestAsync(phone, "acp.list", new { window = true, remote = true });
        Ok(list);
        var chat = list.GetProperty("result").GetProperty("sessions").EnumerateArray().Single(c => c.GetProperty("sessionId").GetString() == "perm-window");
        Assert.Equal("ask", chat.GetProperty("permission").GetString());

        // A reader that attaches later is shown the approval too: it is in the chat's record.
        Ok(await RequestAsync(window, "acp.detach", new { sessionId = "perm-window" }));
        await using var later = await ConnectAsync();
        Ok(await RequestAsync(later, "acp.attach", new { sessionId = "perm-window", correlationId = "later", window = true }));
        var replay = await ReadUntilAsync(later, "acp.attached");
        Assert.Contains(replay, n => n.GetProperty("method").GetString() == "acp.permissionAutoApproved");
        Assert.Equal("ask", Last(replay, "acp.attached").GetProperty("permission").GetString());
    }

    [SkippableFact]
    public async Task TheUsersChoice_IsRememberedForTheNextChatOfThatAgentInThatProject()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        await using var window = await ConnectAsync();
        using var temp = TestTempDir.Create("acp-perm");
        var project = temp.Path;
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "perm-first", command, cwd = project, window = true }));
        await ReadUntilAsync(window, "acp.created");
        var set = await RequestAsync(window, "acp.setPermission", new { sessionId = "perm-first", level = "accept-edits", window = true });
        Ok(set);

        window.Notifications.Clear();
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "perm-second", command, cwd = project, window = true, defaultPermission = "ask" }));
        var second = Last(await ReadUntilAsync(window, "acp.created"), "acp.created");
        Assert.Equal("accept-edits", second.GetProperty("permission").GetString());
        Assert.Equal("remembered", second.GetProperty("permissionSource").GetString());

        // An agent's own change is not the user's choice, and is not remembered.
        Ok(await RequestAsync(window, "acp.detach", new { sessionId = "perm-second" }));
        await using var agent = await ConnectAsync();
        Ok(await RequestAsync(agent, "acp.attach", new { sessionId = "perm-second", correlationId = "agent" }));
        Ok(await RequestAsync(agent, "acp.setPermission", new { sessionId = "perm-second", level = "ask" }));
        window.Notifications.Clear();
        await RequestAsync(window, "acp.create", new { sessionId = "perm-third", command, cwd = project, window = true });
        Assert.Equal("accept-edits", Last(await ReadUntilAsync(window, "acp.created"), "acp.created").GetProperty("permission").GetString());
    }

    /// <summary>
    /// <c>chat open</c> has the window create the chat: the window's connection, but not the user's act. And a resume
    /// continues at the conversation's own level, whatever the project remembers by then.
    /// </summary>
    [SkippableFact]
    public async Task AChatACallerOpened_IsNeverAtAllowAll_AndAResumeKeepsItsOwnLevel()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        await using var window = await ConnectAsync();

        var refused = await RequestAsync(window, "acp.create", new { sessionId = "open-all", command, cwd = Cwd, permission = "allow-all", openedByCaller = true, window = true });
        Assert.Equal("user-only", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "open-default", command, cwd = Cwd, defaultPermission = "allow-all", openedByCaller = true, window = true }));
        Assert.Equal("ask", Last(await ReadUntilAsync(window, "acp.created"), "acp.created").GetProperty("permission").GetString());

        window.Notifications.Clear();
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "lowered", command, cwd = Cwd, permission = "allow-all", window = true }));
        await ReadUntilAsync(window, "acp.created");
        Ok(await RequestAsync(window, "acp.setPermission", new { sessionId = "lowered", level = "ask", window = true }));
        var list = await RequestAsync(window, "acp.list");
        var row = list.GetProperty("result").GetProperty("sessions").EnumerateArray().Single(r => r.GetProperty("sessionId").GetString() == "lowered");
        var conversation = row.GetProperty("agentSessionId").GetString();
        Assert.False(string.IsNullOrEmpty(conversation));

        window.Notifications.Clear();
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "again", command, cwd = Cwd, permission = "allow-all", resumeAgentSessionId = conversation, window = true }));
        var again = Last(await ReadUntilAsync(window, "acp.created"), "acp.created");
        Assert.Equal(("ask", "resumed"), (again.GetProperty("permission").GetString(), again.GetProperty("permissionSource").GetString()));
    }

    /// <summary>The standing answers are the user's: made from the request the daemon holds, listed, removable, and no agent's to touch.</summary>
    [SkippableFact]
    public async Task ReviewAnswers_AreTheUsersOnly_AndApplyToTheNextRequest()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        using var project = new BeagleTerm.Tests.Review.ReviewProject();
        await using var window = await ConnectAsync();
        await using var agent = await ConnectAsync();

        var refused = await RequestAsync(agent, "acp.create", new { sessionId = "r0", command, cwd = project.Root, permission = "review" });
        Assert.Equal("user-only", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "r1", command, cwd = project.Root, permission = "review", window = true }));
        Ok(await RequestAsync(window, "acp.input", new { sessionId = "r1", content = "/cmd cat notes.txt" }));
        var allowed = Last(await ReadUntilAsync(window, "acp.permissionAutoApproved"), "acp.permissionAutoApproved");
        Assert.Equal(("reads files in the project", "cat notes.txt", "review"),
            (allowed.GetProperty("reason").GetString(), allowed.GetProperty("subject").GetString(), allowed.GetProperty("level").GetString()));
        await ReadUntilAsync(window, "acp.idle");

        var requestId = allowed.GetProperty("requestId").GetString();
        foreach (var (method, args) in new (string, object)[]
        {
            ("acp.reviewRule", new { sessionId = "r1", permissionId = requestId, answer = "allow" }), ("acp.reviewRules", new { }), ("acp.removeReviewRule", new { id = "x" }),
        })
            Assert.Equal("user-only", (await RequestAsync(agent, method, args)).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        Ok(await RequestAsync(window, "acp.reviewRule", new { sessionId = "r1", permissionId = requestId, answer = "ask", window = true }));
        var rules = await RequestAsync(window, "acp.reviewRules", new { window = true });
        var rule = Assert.Single(rules.GetProperty("result").GetProperty("rules").EnumerateArray());
        Assert.Equal(("ask", "cat notes.txt"), (rule.GetProperty("answer").GetString(), rule.GetProperty("subject").GetString()));

        window.Notifications.Clear();
        Ok(await RequestAsync(window, "acp.input", new { sessionId = "r1", content = "/cmd cat notes.txt" }));
        var asked = Last(await ReadUntilAsync(window, "acp.permissionRequest"), "acp.permissionRequest").GetProperty("request").GetString()!;
        Assert.Contains("always be asked", asked);

        Ok(await RequestAsync(window, "acp.removeReviewRule", new { id = rule.GetProperty("id").GetString(), window = true }));
        Assert.Empty((await RequestAsync(window, "acp.reviewRules", new { window = true })).GetProperty("result").GetProperty("rules").EnumerateArray());
        Assert.True((await RequestAsync(window, "acp.reviewRule", new { sessionId = "r1", permissionId = "made-up", answer = "allow", window = true })).TryGetProperty("error", out _));
    }

    /// <summary>
    /// An agent's own mode can do what Allow all does, with no record: only the user puts it there. And a chat whose
    /// agent starts in such a mode says so, and is brought back to one that asks.
    /// </summary>
    [SkippableFact]
    public async Task AnAgentsOwnSkippingMode_IsTheUsersToChoose()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        command += " --modes=agy";
        await using var agent = await ConnectAsync();
        Ok(await RequestAsync(agent, "acp.create", new { sessionId = "mode-agent", command, cwd = Cwd }));
        await ReadUntilAsync(agent, "acp.configOptions");
        var refused = await RequestAsync(agent, "acp.setConfigOption", new { sessionId = "mode-agent", optionId = "mode", value = "accept-edits" });
        Assert.Equal("user-only", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Ok(await RequestAsync(agent, "acp.setConfigOption", new { sessionId = "mode-agent", optionId = "mode", value = "plan" }));

        await using var window = await ConnectAsync();
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "mode-window", command, cwd = Cwd, window = true }));
        await ReadUntilAsync(window, "acp.configOptions");
        window.Notifications.Clear();
        Ok(await RequestAsync(window, "acp.setConfigOption", new { sessionId = "mode-window", optionId = "mode", value = "accept-edits" }));
        Assert.Equal("Accept edits", Last(await ReadUntilAsync(window, "acp.configOptions"), "acp.configOptions").GetProperty("skipsQuestions").GetString());
    }

    /// <summary>
    /// Starting a chat, and changing an agent's settings, need only the phone's Agent chats scope; Allow all needs Full
    /// terminal, which the web host checks on <c>acp:setPermission</c> alone. So neither of the others may amount to it.
    /// </summary>
    [SkippableFact]
    public async Task APhone_ReachesAllowAllOnlyThroughTheLevel_NeverByStartingAChatOrByAnAgentsOwnMode()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or mock-acp.js unavailable");
        await using var phone = await ConnectAsync();

        Ok(await RequestAsync(phone, "acp.create", new { sessionId = "phone-default", command, cwd = Cwd, defaultPermission = "allow-all", window = true, remote = true }));
        Assert.Equal("ask", Last(await ReadUntilAsync(phone, "acp.created"), "acp.created").GetProperty("permission").GetString());
        var asked = await RequestAsync(phone, "acp.create", new { sessionId = "phone-asked", command, cwd = Cwd, permission = "allow-all", window = true, remote = true });
        Assert.Equal("user-only", asked.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());

        phone.Notifications.Clear();
        Ok(await RequestAsync(phone, "acp.create", new { sessionId = "phone-mode", command = command + " --modes=agy", cwd = Cwd, window = true, remote = true }));
        await ReadUntilAsync(phone, "acp.configOptions");
        var reviews = await RequestAsync(phone, "acp.create", new { sessionId = "phone-review", command, cwd = Cwd, permission = "review", window = true, remote = true });
        Assert.Equal("user-only", reviews.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        foreach (var bypass in new[] { "bypassPermissions", "yolo" })
        {
            var refused = await RequestAsync(phone, "acp.setConfigOption", new { sessionId = "phone-mode", optionId = "mode", value = bypass, window = true, remote = true });
            Assert.True(refused.TryGetProperty("error", out var error), $"a phone put the agent in {bypass}");
            Assert.Equal("user-only", error.GetProperty("data").GetProperty("reason").GetString());
        }
        Ok(await RequestAsync(phone, "acp.setConfigOption", new { sessionId = "phone-mode", optionId = "mode", value = "accept-edits", window = true, remote = true }));
    }

    /// <summary>In Codex's <c>agent</c> mode Codex judges its commands itself, which is the user's choice at the window only.</summary>
    [SkippableFact]
    public async Task CodexsOwnJudgement_IsChosenAtTheWindowOnly()
    {
        Skip.If(MockAcpCommand() is null, "Node or mock-acp.js unavailable");
        using var bin = TestTempDir.Create("codex");
        var command = BeagleTerm.Tests.Acp.AcpPermissionLevelLifecycleTests.CodexCommand(bin, MockAcpCommand() + " --modes=codex");
        foreach (var remote in new[] { false, true })
        {
            await using var client = await ConnectAsync();
            var id = remote ? "codex-phone" : "codex-agent";
            // A phone comes through a window's connection and says so; an agent has no window.
            object Set(string value) => remote
                ? new { sessionId = id, optionId = "mode", value, window = true, remote = true }
                : new { sessionId = id, optionId = "mode", value };
            Ok(await RequestAsync(client, "acp.create", remote
                ? new { sessionId = id, command, cwd = Cwd, window = true, remote = true } : new { sessionId = id, command, cwd = Cwd }));
            await ReadUntilAsync(client, "acp.configOptions");
            foreach (var mode in new[] { "agent", "workspace-write", "agent-full-access" })
            {
                var refused = await RequestAsync(client, "acp.setConfigOption", Set(mode));
                Assert.True(refused.TryGetProperty("error", out var error), $"{id} put Codex in {mode}");
                Assert.Equal("user-only", error.GetProperty("data").GetProperty("reason").GetString());
            }
            Ok(await RequestAsync(client, "acp.setConfigOption", Set("read-only")));
        }

        await using var window = await ConnectAsync();
        Ok(await RequestAsync(window, "acp.create", new { sessionId = "codex-window", command, cwd = Cwd, window = true }));
        await ReadUntilAsync(window, "acp.configOptions");
        window.Notifications.Clear();
        Ok(await RequestAsync(window, "acp.setConfigOption", new { sessionId = "codex-window", optionId = "mode", value = "agent", window = true }));
        Assert.Equal("Auto review", Last(await ReadUntilAsync(window, "acp.configOptions"), "acp.configOptions").GetProperty("skipsQuestions").GetString());
    }

    /// <summary>A reply that must have succeeded; its error, if it has one, is the failure message.</summary>
    private static void Ok(JsonElement reply)
    {
        if (reply.TryGetProperty("error", out var error)) Assert.Fail("unexpected error: " + error.GetRawText());
    }

    private static JsonElement Last(List<JsonElement> notifications, string method) =>
        notifications.Last(n => n.GetProperty("method").GetString() == method).GetProperty("params");

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(parameters is null
            ? JsonRpcProtocol.SerializeRequest(id, method)
            : JsonRpcProtocol.SerializeRequest(id, method, parameters));
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("id", out var replyId) && replyId.ValueKind == JsonValueKind.Number && replyId.GetInt32() == id)
                return el;
            if (el.TryGetProperty("method", out var m) && m.GetString() != "$/progress") conn.Notifications.Add(el);
        }
    }

    private static async Task<List<JsonElement>> ReadUntilAsync(Conn conn, string method)
    {
        static bool Is(JsonElement e, string m) => e.TryGetProperty("method", out var x) && x.GetString() == m;
        if (conn.Notifications.Any(e => Is(e, method))) return conn.Notifications;
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (!el.TryGetProperty("method", out var m) || m.GetString() == "$/progress") continue;
            conn.Notifications.Add(el);
            if (Is(el, method)) return conn.Notifications;
        }
    }

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"), Arguments = "--version", RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return null;
            p.WaitForExit(TestTimeouts.Hang);
            if (!p.HasExited || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script}";
    }
}
