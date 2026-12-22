using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A command that failed stays on the dock until the user has seen it. That it was seen is kept with the command's
/// record, so a window that reloads is told in the same list as the failure and never draws an old one again.
/// </summary>
public sealed class BackgroundProcessSeenTests
{
    [Fact]
    public async Task SeenIsKeptWithTheEndedCommand_AndListedWithIt()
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
        Task Send(string type, string payload) => routes[type](JsonDocument.Parse(payload).RootElement);
        async Task<bool> ListedSeen()
        {
            await Send("listBackgroundProcesses", "{}");
            using var list = JsonDocument.Parse(transport.Snapshot().Last(m => m.Contains("\"background:list\"")));
            return Assert.Single(list.RootElement.GetProperty("payload").GetProperty("processes").EnumerateArray())
                .GetProperty("seen").GetBoolean();
        }

        await Send("backgroundExecution", """{ "executionId": "ex-1", "command": "pytest", "sessionId": "tab-1" }""");
        using var created = JsonDocument.Parse(transport.Snapshot().Single(m => m.Contains("\"background:created\"")));
        var processId = created.RootElement.GetProperty("payload").GetProperty("processId").GetString()!;
        var mark = $$"""{ "processId": "{{processId}}" }""";

        // Nothing has ended yet: there is no end to have seen.
        await Send("background:markSeen", mark);
        Assert.False(await ListedSeen());
        Assert.DoesNotContain(transport.Snapshot(), m => m.Contains("\"background:seen\""));

        container.BackgroundManager.Complete(processId, 1);
        Assert.False(await ListedSeen());

        await Send("background:markSeen", mark);
        Assert.Contains(transport.Snapshot(), m => m.Contains("\"background:seen\"") && m.Contains(processId));
        Assert.True(await ListedSeen());
    }
}
