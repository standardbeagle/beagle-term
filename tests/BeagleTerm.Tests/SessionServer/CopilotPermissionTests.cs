using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using GitHub.Copilot.SDK;
using Xunit;
using BeagleTerm.Tests.Helpers;

// Not BeagleTerm.Tests.Copilot / .Acp: those namespaces are excluded from the fast gate, and
// nothing here needs the SDK's CLI — the callbacks are driven directly.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// B01: Copilot's <c>OnPermissionRequest</c> returned <c>Approved</c> for every request, so every
/// shell command, file write and URL fetch the model chose ran unseen. These drive the REAL
/// callbacks <c>copilot.create</c> hands the SDK (for a fresh create and for a resume) and pin
/// the contract that replaced it: the request is asked of the session's owner, waits for an
/// explicit answer to its own id, survives a disconnect, is re-presented on attach without the
/// replay deciding it, and is refused when the session ends.
/// </summary>
public sealed class CopilotPermissionTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private sealed class Wire : IAsyncDisposable
    {
        public readonly MemoryStream Output = new();
        public readonly ServerClient Client;

        public Wire() =>
            Client = new ServerClient(new StreamReader(new MemoryStream()),
                new StreamWriter(Output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });

        public List<JsonElement> Lines()
        {
            byte[] bytes;
            lock (Output) bytes = Output.ToArray();
            var parsed = new List<JsonElement>();
            foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try { parsed.Add(JsonDocument.Parse(line).RootElement.Clone()); }
                catch (JsonException) { /* a line still being written */ }
            }
            return parsed;
        }

        public IEnumerable<JsonElement> Notifications(string method) =>
            Lines().Where(l => l.TryGetProperty("method", out var m) && m.GetString() == method);

        public async Task<JsonElement> WaitForAsync(string method, Func<JsonElement, bool>? match = null)
        {
            var deadline = DateTime.UtcNow + Bound;
            while (DateTime.UtcNow < deadline)
            {
                foreach (var n in Notifications(method))
                    if (match is null || match(n)) return n;
                await Task.Delay(20);
            }
            throw new TimeoutException($"no {method} within {Bound.TotalSeconds}s");
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    private static async Task<JsonElement> CallAsync(CopilotRpcHandler handler, Wire wire, string method, object parameters)
    {
        var id = Random.Shared.Next(1000, int.MaxValue);
        var json = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        var request = JsonRpcProtocol.TryParseRequest(json)!;
        await handler.HandleAsync(method, wire.Client, request, CancellationToken.None).WaitAsync(Bound);
        return wire.Lines().Last(l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);
    }

    private static PermissionRequest ShellRequest(string command = "rm -rf ./build") => new()
    {
        Kind = "shell",
        ToolCallId = "call-1",
        ExtensionData = new Dictionary<string, object>
        {
            ["fullCommandText"] = JsonDocument.Parse(JsonSerializer.Serialize(command)).RootElement.Clone(),
            ["intention"] = "Clean the build output",
        },
    };

    private static Task<PermissionRequestResult> Ask(PermissionRequestHandler? handler, PermissionRequest? request = null)
    {
        Assert.NotNull(handler);
        return handler!(request ?? ShellRequest(), new PermissionInvocation { SessionId = "sdk-id" });
    }

    private static string RequestIdOf(JsonElement notification) =>
        notification.GetProperty("params").GetProperty("requestId").GetString()!;

    private static (CopilotRpcHandler Handler, ConcurrentDictionary<string, ServerClient> Clients) NewHandler()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        return (new CopilotRpcHandler(clients), clients);
    }

    [Theory]
    [InlineData("approve", "approved")]
    [InlineData("deny", "denied-interactively-by-user")]
    [InlineData("cancel", "denied-interactively-by-user")]
    public async Task ARequestWaitsForTheOwnersAnswer_AndTheAnswerIsWhatTheSdkGets(string decision, string expected)
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;
        var (create, _) = handler.SeedOwnedSessionConfigsForTest("perm-1", owner.Client.Id);

        var asked = Ask(create.OnPermissionRequest);
        var request = await owner.WaitForAsync("copilot.permissionRequest");
        var p = request.GetProperty("params");
        Assert.Equal("perm-1", p.GetProperty("sessionId").GetString());
        Assert.Equal("shell", p.GetProperty("kind").GetString());
        Assert.Equal("rm -rf ./build", p.GetProperty("detail").GetString());
        Assert.Equal("Clean the build output", p.GetProperty("intention").GetString());
        Assert.False(asked.IsCompleted, "the request was decided before anyone answered it");

        var reply = await CallAsync(handler, owner, "copilot.permissionResponse",
            new { sessionId = "perm-1", requestId = RequestIdOf(request), decision });
        Assert.True(reply.TryGetProperty("result", out _));

        var result = await asked.WaitAsync(Bound);
        Assert.Equal(expected, result.Kind.Value);
        var resolved = await owner.WaitForAsync("copilot.permissionResolved");
        Assert.Equal(decision, resolved.GetProperty("params").GetProperty("decision").GetString());
    }

    [Fact]
    public async Task ADisconnectLeavesTheRequestWaiting_AndAReattachRePresentsItWithoutDecidingIt()
    {
        var (handler, clients) = NewHandler();
        await using var first = new Wire();
        clients[first.Client.Id] = first.Client;
        var (create, _) = handler.SeedOwnedSessionConfigsForTest("perm-2", first.Client.Id);

        var asked = Ask(create.OnPermissionRequest);
        var requestId = RequestIdOf(await first.WaitForAsync("copilot.permissionRequest"));

        // The window goes away. Ownership is released; the question is not answered by it.
        clients.TryRemove(first.Client.Id, out _);
        await handler.CleanupClient(first.Client.Id).WaitAsync(Bound);
        Assert.Null(handler.SessionStateForTest("perm-2").Owner);
        await Task.Delay(100);
        Assert.False(asked.IsCompleted, "a client disconnect decided a permission request");

        await using var second = new Wire();
        clients[second.Client.Id] = second.Client;
        await CallAsync(handler, second, "copilot.attach", new { sessionId = "perm-2", correlationId = "re-1" });

        // The replay re-sends the request as history; the closing attached says it is still live.
        Assert.Contains(second.Notifications("copilot.permissionRequest"), n => RequestIdOf(n) == requestId);
        var attached = await second.WaitForAsync("copilot.attached");
        var pending = attached.GetProperty("params").GetProperty("pendingPermissions").EnumerateArray().ToList();
        Assert.Equal(requestId, Assert.Single(pending).GetProperty("requestId").GetString());
        await Task.Delay(100);
        Assert.False(asked.IsCompleted, "replaying the transcript decided a permission request");

        var reply = await CallAsync(handler, second, "copilot.permissionResponse",
            new { sessionId = "perm-2", requestId, decision = "approve" });
        Assert.True(reply.TryGetProperty("result", out _));
        Assert.Equal(PermissionRequestResultKind.Approved, (await asked.WaitAsync(Bound)).Kind);
    }

    [Fact]
    public async Task AnAnsweredRequestIsNotReportedPendingOnTheNextAttach()
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;
        var (create, _) = handler.SeedOwnedSessionConfigsForTest("perm-3", owner.Client.Id);

        var asked = Ask(create.OnPermissionRequest);
        var requestId = RequestIdOf(await owner.WaitForAsync("copilot.permissionRequest"));
        await CallAsync(handler, owner, "copilot.permissionResponse", new { sessionId = "perm-3", requestId, decision = "deny" });
        await asked.WaitAsync(Bound);

        await using var again = new Wire();
        clients[again.Client.Id] = again.Client;
        await CallAsync(handler, again, "copilot.attach",
            new { sessionId = "perm-3", correlationId = "re-2", takeover = owner.Client.Id });
        var attached = await again.WaitForAsync("copilot.attached");
        Assert.Empty(attached.GetProperty("params").GetProperty("pendingPermissions").EnumerateArray());
    }

    [Fact]
    public async Task AResumedSessionAsksExactlyAsAFreshOneDoes()
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;
        var (_, resume) = handler.SeedOwnedSessionConfigsForTest("perm-4", owner.Client.Id);

        var asked = Ask(resume.OnPermissionRequest);
        var requestId = RequestIdOf(await owner.WaitForAsync("copilot.permissionRequest"));
        Assert.False(asked.IsCompleted, "a resumed session approved without asking");

        await CallAsync(handler, owner, "copilot.permissionResponse", new { sessionId = "perm-4", requestId, decision = "deny" });
        Assert.Equal(PermissionRequestResultKind.DeniedInteractivelyByUser, (await asked.WaitAsync(Bound)).Kind);
    }

    [Theory]
    [InlineData("kill")]
    [InlineData("shutdown")]
    public async Task EndingTheSessionRefusesWhatItWasWaitingToRun(string how)
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;
        var (create, _) = handler.SeedOwnedSessionConfigsForTest("perm-5", owner.Client.Id);

        var asked = Ask(create.OnPermissionRequest);
        await owner.WaitForAsync("copilot.permissionRequest");

        if (how == "kill")
            await CallAsync(handler, owner, "copilot.kill", new { sessionId = "perm-5" });
        else
            handler.SimulateSessionShutdownForTest("perm-5");

        Assert.Equal(PermissionRequestResultKind.DeniedCouldNotRequestFromUser, (await asked.WaitAsync(Bound)).Kind);
    }

    [Fact]
    public async Task AnAnswerThatDecidesNothingIsAnError_NotAnOk()
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;
        var (create, _) = handler.SeedOwnedSessionConfigsForTest("perm-6", owner.Client.Id);
        var asked = Ask(create.OnPermissionRequest);
        var requestId = RequestIdOf(await owner.WaitForAsync("copilot.permissionRequest"));

        var stale = await CallAsync(handler, owner, "copilot.permissionResponse",
            new { sessionId = "perm-6", requestId = "perm-not-asked", decision = "approve" });
        Assert.Contains("no longer waiting", stale.GetProperty("error").GetProperty("message").GetString());

        var bogus = await CallAsync(handler, owner, "copilot.permissionResponse",
            new { sessionId = "perm-6", requestId, decision = "yes please" });
        Assert.Equal(JsonRpcProtocol.InvalidParams, bogus.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(asked.IsCompleted, "an unrecognised decision answered the request");

        await CallAsync(handler, owner, "copilot.permissionResponse", new { sessionId = "perm-6", requestId, decision = "approve" });
        await asked.WaitAsync(Bound);
        var twice = await CallAsync(handler, owner, "copilot.permissionResponse",
            new { sessionId = "perm-6", requestId, decision = "deny" });
        Assert.True(twice.TryGetProperty("error", out _), "a second answer to one request reported success");
    }

    [Fact]
    public async Task AnotherWindowCannotAnswerForTheOwner()
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;
        var (create, _) = handler.SeedOwnedSessionConfigsForTest("perm-7", owner.Client.Id);
        var asked = Ask(create.OnPermissionRequest);
        var requestId = RequestIdOf(await owner.WaitForAsync("copilot.permissionRequest"));

        await using var intruder = new Wire();
        var refused = await CallAsync(handler, intruder, "copilot.permissionResponse",
            new { sessionId = "perm-7", requestId, decision = "approve" });
        Assert.Equal(OwnershipGuard.RefusedMessage, refused.GetProperty("error").GetProperty("message").GetString());
        await Task.Delay(100);
        Assert.False(asked.IsCompleted);
    }

    [Fact]
    public async Task OnlyAnExplicitApproveAllSkipsTheQuestion_AndAOneShotIsRefused()
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;

        var (unrestricted, _) = handler.SeedOwnedSessionConfigsForTest("perm-8", owner.Client.Id, permissionMode: "approveAll");
        Assert.Equal(PermissionRequestResultKind.Approved, (await Ask(unrestricted.OnPermissionRequest).WaitAsync(Bound)).Kind);

        // Anything that is not exactly the opt-in asks.
        var (typo, _) = handler.SeedOwnedSessionConfigsForTest("perm-9", owner.Client.Id, permissionMode: "approve-all");
        var asked = Ask(typo.OnPermissionRequest);
        await owner.WaitForAsync("copilot.permissionRequest", n => n.GetProperty("params").GetProperty("sessionId").GetString() == "perm-9");
        Assert.False(asked.IsCompleted);

        // A one-shot has nobody to ask and nothing reattaches to it.
        var (oneShot, _) = handler.SeedOwnedSessionConfigsForTest("perm-10", owner.Client.Id, ephemeral: true);
        Assert.Equal(PermissionRequestResultKind.DeniedCouldNotRequestFromUser,
            (await Ask(oneShot.OnPermissionRequest).WaitAsync(Bound)).Kind);
        Assert.DoesNotContain(owner.Notifications("copilot.permissionRequest"),
            n => n.GetProperty("params").GetProperty("sessionId").GetString() is "perm-8" or "perm-10");
    }

    [Fact]
    public async Task ConversationalInputStaysSeparateFromToolPermission()
    {
        var (handler, clients) = NewHandler();
        await using var owner = new Wire();
        clients[owner.Client.Id] = owner.Client;
        var (create, _) = handler.SeedOwnedSessionConfigsForTest("perm-11", owner.Client.Id);

        var permission = Ask(create.OnPermissionRequest);
        var requestId = RequestIdOf(await owner.WaitForAsync("copilot.permissionRequest"));
        var input = create.OnUserInputRequest!(new UserInputRequest { Question = "Which branch?", AllowFreeform = true },
            new UserInputInvocation { SessionId = "sdk-id" });
        await owner.WaitForAsync("copilot.inputRequest");

        // A typed answer answers the question, never the tool.
        await CallAsync(handler, owner, "copilot.send", new { sessionId = "perm-11", content = "yes" });
        Assert.Equal("yes", (await input.WaitAsync(Bound)).Answer);
        await Task.Delay(100);
        Assert.False(permission.IsCompleted, "a conversational answer approved a tool");

        await CallAsync(handler, owner, "copilot.permissionResponse", new { sessionId = "perm-11", requestId, decision = "deny" });
        Assert.Equal(PermissionRequestResultKind.DeniedInteractivelyByUser, (await permission.WaitAsync(Bound)).Kind);
    }
}

/// <summary>The SDK-agnostic rules both Copilot surfaces share (daemon and GUI fallback).</summary>
public sealed class AgentPermissionPromptsTests
{
    [Fact]
    public async Task ReleaseRefusesWhatIsWaiting_AndAFinalReleaseRefusesWhatIsAskedLater()
    {
        var prompts = new AgentPermissionPrompts();
        var (_, first) = prompts.Open("write", null, null);
        Assert.Equal(1, prompts.ReleaseAll(final: false));
        Assert.Equal(AgentPermissionDecision.Released, await first.WaitAsync(TestTimeouts.Hang));

        var (_, afterAbort) = prompts.Open("write", null, null);
        Assert.False(afterAbort.IsCompleted, "a non-final release must let the next turn ask");

        prompts.ReleaseAll();
        Assert.Equal(AgentPermissionDecision.Released, await afterAbort.WaitAsync(TestTimeouts.Hang));
        var (_, late) = prompts.Open("write", null, null);
        Assert.Equal(AgentPermissionDecision.Released, await late.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public void ARespondCannotForgeARelease_AndAnswersOnlyItsOwnId()
    {
        var prompts = new AgentPermissionPrompts();
        var (a, aTask) = prompts.Open("shell", null, null);
        var (b, bTask) = prompts.Open("url", null, null);

        Assert.False(prompts.Respond(a.RequestId, AgentPermissionDecision.Released));
        Assert.True(prompts.Respond(b.RequestId, AgentPermissionDecision.Approve));
        Assert.False(aTask.IsCompleted);
        Assert.True(bTask.IsCompletedSuccessfully);
        Assert.Equal(a.RequestId, Assert.Single(prompts.Snapshot()).RequestId);
    }

    [Theory]
    [InlineData(null, AgentPermissionMode.Ask)]
    [InlineData("", AgentPermissionMode.Ask)]
    [InlineData("ask", AgentPermissionMode.Ask)]
    [InlineData("ApproveAll", AgentPermissionMode.Ask)]
    [InlineData("approveAll", AgentPermissionMode.ApproveAll)]
    public void OnlyTheExactOptInIsUnrestricted(string? value, AgentPermissionMode expected) =>
        Assert.Equal(expected, AgentPermissionPrompts.ParseMode(value));

    [Fact]
    public void DisplayTextIsBounded()
    {
        var huge = new string('x', AgentPermissionPrompts.MaxFieldChars * 3);
        var prompt = AgentPermissionPrompts.Describe("perm-x", "shell", null,
            new Dictionary<string, object> { ["fullCommandText"] = huge });
        Assert.True(prompt.Detail!.Length <= AgentPermissionPrompts.MaxFieldChars + 1);
        Assert.Equal("Run a shell command", prompt.Title);
    }
}
