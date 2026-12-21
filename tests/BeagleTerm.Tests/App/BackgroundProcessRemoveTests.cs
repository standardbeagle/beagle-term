using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Background execution runs in the session it was started from, so a background record's
/// <c>SessionId</c> is the TAB's session. Removing the record from the sidebar used to unregister
/// that session (and close its GUI companion) — a leftover of a design where backgrounding swapped
/// the tab onto a fresh session — which cut the live tab off from its bridge.
/// </summary>
public sealed class BackgroundProcessRemoveTests
{
    [Fact]
    public async Task RemovingABackgroundRecord_LeavesTheTabsSessionRegistered()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        container.LocalBridgeManager.BridgeFactory = _ =>
            Task.FromResult<ISessionBridge?>(new CreateSessionDispatchTests.ScriptedBridge());
        Assert.True(await container.LocalBridgeManager.TryInitializeAsync());
        container.SessionContextManager.RegisterLocalBridgeSession("tab-1", "sm-1");

        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var handler = new BackgroundExecutionHandler(new MessageSender(transport, options),
            container.BackgroundManager, container.SessionContextManager, options);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes["backgroundExecution"](JsonDocument.Parse(
            """{ "executionId": "ex-1", "command": "Start-Sleep 5", "sessionId": "tab-1" }""").RootElement);
        var created = JsonDocument.Parse(transport.Snapshot().Single(m => m.Contains("\"background:created\"")));
        var processId = created.RootElement.GetProperty("payload").GetProperty("processId").GetString()!;

        await routes["removeBackgroundProcess"](JsonDocument.Parse(
            $$"""{ "processId": "{{processId}}" }""").RootElement);

        Assert.Contains(transport.Snapshot(), m => m.Contains("\"background:removed\"") && m.Contains("\"success\":true"));
        Assert.Null(container.BackgroundManager.Get(processId));
        Assert.True(container.SessionContextManager.IsRegistered("tab-1"));
        Assert.True(container.SessionContextManager.IsRegistered("sm-1"));
    }
}
