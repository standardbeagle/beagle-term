using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Sessions;
using Xunit;

// Deliberately NOT BeagleTerm.Tests.Acp: the fast gate excludes that namespace (it holds the
// SDK-backed /acp suites). Every test in this file is hermetic — ParseConfigOptions is pure JSON
// parsing, and the channel/scope tests spawn no agent process (LocalAcpChannel/RemoteAcpChannel
// are exercised only up to the point where they would start one, via FakeBridgeManager or a
// cwd-resolution failure that throws before spawning) — so this must run on every change.
namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// Covers the channel seam and the agent-reported config model.
///
/// The seam exists because local-vs-remote used to be re-decided inside every ACP handler
/// method, so the two paths could drift and had. These assert the properties that keep them
/// from drifting again: one uniform event stream, and config that comes from the agent.
/// </summary>
public class AcpChannelTests
{
    // --- configOptions parsing ------------------------------------------------------------
    // An ACP agent reports its settings in the session/new result; the client does not read
    // the agent's config files. Dropping this block is why /acp had no model picker.

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement;

    /// <summary>Invokes the private parser through a real session/new-shaped payload.</summary>
    private static IReadOnlyList<AcpConfigOption> Parse(string raw)
    {
        var method = typeof(AcpService).GetMethod(
            "ParseConfigOptions",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        return (IReadOnlyList<AcpConfigOption>)method.Invoke(null, [Json(raw)])!;
    }

    [Fact]
    public void ParseConfigOptions_ReadsOpencodeSessionNewShape()
    {
        // Trimmed from a real `opencode acp` session/new result.
        var options = Parse("""
        {
          "sessionId": "ses_abc",
          "configOptions": [
            { "id": "model", "name": "Model", "category": "model", "type": "select",
              "currentValue": "kimi-for-coding/k3",
              "options": [
                { "value": "zai-coding-plan/glm-4.7", "name": "Z.AI Coding Plan/GLM-4.7" },
                { "value": "kimi-for-coding/k3", "name": "Kimi/K3" }
              ] },
            { "id": "effort", "category": "thought_level", "type": "select",
              "currentValue": "low", "options": [ { "value": "low" }, { "value": "high" } ] }
          ]
        }
        """);

        Assert.Equal(2, options.Count);

        var model = options[0];
        Assert.Equal("model", model.Id);
        Assert.Equal("Model", model.Name);
        Assert.Equal("select", model.Type);
        Assert.Equal("kimi-for-coding/k3", model.CurrentValue);
        Assert.Equal(2, model.Options.Count);
        Assert.Equal("Kimi/K3", model.Options[1].Name);

        // name is optional on a choice — value alone is enough to select it.
        Assert.Null(options[1].Options[0].Name);
        Assert.Equal("low", options[1].Options[0].Value);
    }

    [Fact]
    public void ParseConfigOptions_ReturnsEmptyWhenAgentReportsNone()
    {
        // Legitimate: not every ACP agent exposes settings. Must not throw.
        Assert.Empty(Parse("""{ "sessionId": "ses_abc" }"""));
    }

    [Fact]
    public void ParseConfigOptions_SkipsMalformedEntriesRatherThanFailingTheSession()
    {
        // A session that handshook successfully must not be torn down by one bad option.
        var options = Parse("""
        {
          "configOptions": [
            "not-an-object",
            { "name": "missing id" },
            { "id": "mode", "currentValue": "build",
              "options": [ { "name": "no value" }, { "value": "build" } ] }
          ]
        }
        """);

        var mode = Assert.Single(options);
        Assert.Equal("mode", mode.Id);
        Assert.Equal("build", Assert.Single(mode.Options).Value);
    }

    [Fact]
    public void ParseConfigOptions_ToleratesWrongTypeForOptionsArray()
    {
        var options = Parse("""{ "configOptions": { "id": "model" } }""");
        Assert.Empty(options);
    }

    [Fact]
    public void ParseConfigOptions_ReadsTheSetConfigOptionReply()
    {
        // set_config_option replies with the full updated option set — the same `configOptions`
        // shape as session/new — so the reply is applied directly instead of waiting for a
        // notification that may never come. Captured from a real reply.
        var options = Parse("""
        {
          "configOptions": [
            { "id": "model", "name": "Model", "category": "model", "type": "select",
              "currentValue": "zai-coding-plan/glm-5-turbo",
              "options": [ { "value": "zai-coding-plan/glm-5-turbo", "name": "Z.AI/GLM-5-Turbo" } ] }
          ]
        }
        """);

        var model = Assert.Single(options);
        Assert.Equal("zai-coding-plan/glm-5-turbo", model.CurrentValue);
    }

    // --- channel contract -----------------------------------------------------------------

    [Fact]
    public void AcpChannelEvent_CarriesFrontendTypeAndPayload()
    {
        // Events travel as (type, payload) rather than one C# event per concept, so a channel
        // forwards a new protocol event with no edit. acp:configOptions needed zero changes.
        var e = new AcpChannelEvent("acp:configOptions", new { sessionId = "s1" });
        Assert.Equal("acp:configOptions", e.Type);
        Assert.NotNull(e.Payload);
    }

    [Fact]
    public void AcpCreateRequest_CarriesTheSessionItRunsIn()
    {
        // A request names its session; it does not carry a resolved directory. Command/prompt
        // stay optional (a null command means "the configured default agent"), but Scope is
        // `required` so a caller cannot omit the one thing that says where the work happens.
        var request = new AcpCreateRequest { SessionId = "agent-1", Scope = SessionScope.For("sm-7") };

        Assert.Equal("agent-1", request.SessionId);
        Assert.Equal("sm-7", request.Scope.SessionId);
        Assert.Null(request.Command);
        Assert.Null(request.InitialPrompt);

        // Plain scope = "the session exactly as it stands".
        Assert.Null(request.Scope.Derivation);
    }

    [Fact]
    public void SessionScope_OverrideIsADerivedSideSession_NotAMutation()
    {
        var parent = SessionScope.For("sm-7");
        var derived = parent.DeriveAt("/srv/app");

        // The derived scope stays anchored to its parent session, so the HOST is inherited —
        // it is a side session, not a free-floating path.
        Assert.Equal("sm-7", derived.SessionId);
        Assert.Equal("/srv/app", derived.Derivation?.Cwd);

        // ...and deriving one leaves the parent alone. An override that mutated the session
        // would silently relocate every later command issued in it.
        Assert.Null(parent.Derivation);
    }

    [Fact]
    public void LocalAcpChannel_ImplementsTheChannelContract()
    {
        // Guards the seam itself: if an operation is added to IAcpChannel, the local channel
        // must implement it rather than the handler growing another branch.
        Assert.True(typeof(IAcpChannel).IsAssignableFrom(typeof(LocalAcpChannel)));

        foreach (var name in new[]
                 {
                     nameof(IAcpChannel.CreateSessionAsync),
                     nameof(IAcpChannel.SendMessageAsync),
                     nameof(IAcpChannel.CloseSessionAsync),
                     nameof(IAcpChannel.AbortAsync),
                     nameof(IAcpChannel.RespondPermissionAsync),
                     nameof(IAcpChannel.SetConfigOptionAsync),
                 })
        {
            Assert.NotNull(typeof(LocalAcpChannel).GetMethod(name));
        }
    }

    [Fact]
    public async Task LocalAcpChannel_ForwardsServiceEventsAsChannelEvents()
    {
        await using var service = new AcpService();
        using var channel = new LocalAcpChannel(service);

        var seen = new List<AcpChannelEvent>();
        channel.Event += seen.Add;

        // Raise a service-level event through the public surface the service uses internally.
        var evt = typeof(AcpService).GetField("ConfigOptionsReceived",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var handler = (Action<string, IReadOnlyList<AcpConfigOption>>?)evt!.GetValue(service);
        handler?.Invoke("s1", [new AcpConfigOption { Id = "model", CurrentValue = "x" }]);

        var e = Assert.Single(seen);
        Assert.Equal("acp:configOptions", e.Type);
    }

    // --- no channel invents a directory ---------------------------------------------------
    // Both channels must refuse the same way. The remote one used to pass an unresolved cwd
    // through as null, and the daemon then started the agent in whatever directory it had
    // inherited — for a wsl.exe-launched daemon, a Windows-mapped path like /mnt/c/Windows.
    // An agent in the wrong directory answers confidently about the wrong project.

    [Fact]
    public async Task LocalAcpChannel_RefusesToStartWhenTheSessionHasNoResolvableCwd()
    {
        await using var service = new AcpService();
        using var channel = new LocalAcpChannel(service, (_, _) => Task.FromResult<string?>(null));

        var request = new AcpCreateRequest { SessionId = "agent-1", Scope = SessionScope.For("sm-7") };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => channel.CreateSessionAsync(request));
        Assert.Contains("sm-7", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoteAcpChannel_RefusesToStartWhenTheSessionHasNoResolvableCwd()
    {
        // The fake bridge answers sm.get-env with {}, i.e. a session that reports no directory —
        // the shape of a dead or still-connecting bridge.
        var manager = new BeagleTerm.Tests.PowerShell.FakeBridgeManager();
        using var context = new BeagleTerm.PowerShell.BridgeSessionContext(
            manager, new BeagleTerm.Pty.Transport.WslTransportConfig { Distro = "Ubuntu" }, "sm-7")
        {
            SessionManagerId = "sm-7",
        };
        using var channel = new RemoteAcpChannel(context);

        var request = new AcpCreateRequest { SessionId = "agent-1", Scope = SessionScope.For("sm-7") };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => channel.CreateSessionAsync(request));
        Assert.Contains("sm-7", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            manager.Bridge.SentRequests, r => r.Method == "acp.create");
    }

    [Fact]
    public async Task RemoteAcpChannel_DerivedScopeStillNamesItsOwnDirectory()
    {
        // A derived scope carries a path the caller already knows is on the target host, so it
        // must not be dragged down by the guard above.
        var manager = new BeagleTerm.Tests.PowerShell.FakeBridgeManager();
        using var context = new BeagleTerm.PowerShell.BridgeSessionContext(
            manager, new BeagleTerm.Pty.Transport.WslTransportConfig { Distro = "Ubuntu" }, "sm-7")
        {
            SessionManagerId = "sm-7",
        };
        using var channel = new RemoteAcpChannel(context);

        var request = new AcpCreateRequest
        {
            SessionId = "agent-1",
            Scope = SessionScope.For("sm-7").DeriveAt("/srv/app"),
        };

        await channel.CreateSessionAsync(request);

        Assert.Contains(manager.Bridge.SentRequests, r => r.Method == "acp.create");
    }

    [Fact]
    public async Task AcpService_RefusesAnEmptyCwdRatherThanUsingItsOwn()
    {
        // The backstop behind both channels. This was the last of the four fallbacks SessionScope
        // describes, and the only one whose answer was the PROCESS's cwd.
        await using var service = new AcpService();

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateSessionAsync(null, null, "some-agent", "s1"));
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateSessionAsync(null, "", "some-agent", "s1"));
    }

    [Fact]
    public async Task LocalAcpChannel_StopsForwardingAfterDispose()
    {
        // The channel outlives no session: a leaked subscription would double-forward every
        // event after a reconnect (see .claude/rules/event-subscriptions.md).
        var service = new AcpService();
        var channel = new LocalAcpChannel(service);

        var seen = new List<AcpChannelEvent>();
        channel.Event += seen.Add;
        channel.Dispose();

        var evt = typeof(AcpService).GetField("ConfigOptionsReceived",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var handler = (Action<string, IReadOnlyList<AcpConfigOption>>?)evt!.GetValue(service);
        handler?.Invoke("s1", [new AcpConfigOption { Id = "model" }]);

        Assert.Empty(seen);
        await service.DisposeAsync();
    }
}
