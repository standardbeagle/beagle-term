using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.App;
using Xunit;
using BeagleTerm.Tests.Helpers;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What a local tab waits for between asking for its session and being told it has one: the GUI
/// side of <c>createSession</c>, from the route being invoked to <c>session:created</c>, with the
/// local bridge already up (as it is for every tab after the first).
///
/// <para>
/// Before the companion was removed this measured a whole in-process <c>PowerShellHost</c> build
/// per call — the 6.6–10.9s per tab the installed app logged. Reported, never asserted: the value
/// is the number, and a timing threshold here would be a flake generator. Run it explicitly:
/// <c>tman testf "FullyQualifiedName~CreateSessionCostProbe"</c>; the numbers are written to the
/// test output and to <c>%TEMP%/beagle-createSession-probe.txt</c>.
/// </para>
/// </summary>
[Trait("Category", "Perf")]
public class CreateSessionCostProbe
{
    private readonly ITestOutputHelper _out;

    public CreateSessionCostProbe(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task CreateSession_CostPerTab()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var bridge = new CreateSessionDispatchTests.ScriptedBridge();
        container.LocalBridgeManager.BridgeFactory = _ => Task.FromResult<ISessionBridge?>(bridge);
        Assert.True(await container.LocalBridgeManager.TryInitializeAsync());

        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new TerminalExecutionHandler(sender, sm, container.SessionContextManager,
            container.BackgroundManager, container.PtySessionManager, container.NotificationService,
            container.LayoutService);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        var lines = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var sw = Stopwatch.StartNew();
            await routes["createSession"](JsonDocument.Parse(
                    $$"""{ "name": "PowerShell", "processId": "p{{i}}", "sessionManagerId": "sm-{{i}}", "correlationId": "c{{i}}" }""")
                .RootElement).WaitAsync(TimeSpan.FromMinutes(2));
            sw.Stop();
            Assert.Contains(transport.Snapshot(), m => m.Contains("\"session:created\"") && m.Contains($"\"c{i}\""));
            lines.Add($"createSession #{i + 1} ({(i == 0 ? "cold" : "warm")}): {sw.Elapsed.TotalMilliseconds,9:F1} ms");
        }

        lines.Add($"GUI PowerShell sessions held afterwards: {sm.ListSessions().Count}");
        foreach (var line in lines) _out.WriteLine(line);
        File.AppendAllLines(Path.Combine(Path.GetTempPath(), "beagle-createSession-probe.txt"),
            [$"--- {DateTime.Now:O}", .. lines]);
    }
}
