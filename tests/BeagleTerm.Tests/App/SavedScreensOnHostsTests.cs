using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Shutdown;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The one switch for the saved lines governs every host (<see cref="SavedScreensOnHosts"/>). Each computer here is a real
/// <see cref="RestartScreens"/> on its own folder; the connections between them are stand-ins.
/// </summary>
public sealed class SavedScreensOnHostsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("screens-on-hosts");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private int _epoch;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task TurnedOff_IsToldToEveryHost_WhenItChanges_AndWhenOneConnectsLater()
    {
        using var here = new SavedScreensOnHosts(_time);
        var (mine, near, late) = (Computer("mine"), Computer("near"), Computer("late"));
        here.Linked(Link(null, mine));
        here.Linked(Link("near", near));
        near.SaveALine();
        late.SaveALine();

        mine.Screens.Set(false);
        mine.SayChanged();
        await UntilAsync(() => near.Files == 0);
        Assert.Equal(1, late.Files);

        here.Linked(Link("late", late));
        await UntilAsync(() => late.Files == 0);
        await UntilAsync(() => here.Hosts.All(h => h.State == SavedScreensHost.Same));
        Assert.Equal(["late", "near"], here.Hosts.Select(h => h.Host));
    }

    [Fact]
    public async Task WhereNobodyChose_NothingIsTold()
    {
        using var here = new SavedScreensOnHosts(_time);
        var host = Computer("host");
        here.Linked(Link(null, Computer("mine")));
        here.Linked(Link("host", host));
        await UntilAsync(() => here.Hosts is [{ State: SavedScreensHost.Same }]);
        Assert.Null(host.Screens.Choice);
    }

    [Fact]
    public async Task AHostThatDoesNotAnswer_IsNamed_AndToldAgain()
    {
        using var here = new SavedScreensOnHosts(_time);
        var (mine, host) = (Computer("mine"), Computer("host"));
        mine.Screens.Set(false);
        host.SaveALine();
        host.Fails = true;
        here.Linked(Link(null, mine));
        here.Linked(Link("host", host));
        await UntilAsync(() => host.Asked > 0);
        Assert.Equal([new SavedScreensHost("host", SavedScreensHost.Waiting)], here.Hosts);

        host.Fails = false;
        await UntilAsync(() =>
        {
            _time.Advance(RetriedPass.FirstRetry);
            return host.Files == 0;
        });
    }

    [Fact]
    public async Task AComputerWhereItWasTurnedOnLongAgo_DoesNotUndoTheOff_AndSaysSo()
    {
        var (mine, other, host) = (Computer("mine"), Computer("other"), Computer("host"));
        other.Screens.Set(true);
        _time.Advance(TimeSpan.FromMinutes(1));
        mine.Screens.Set(false);
        using var here = new SavedScreensOnHosts(_time);
        here.Linked(Link(null, mine));
        here.Linked(Link("host", host));
        await UntilAsync(() => host.Screens.Choice is { On: false });

        using var there = new SavedScreensOnHosts(_time);
        there.Linked(Link(null, other));
        there.Linked(Link("host", host));
        await UntilAsync(() => there.Hosts is [{ State: SavedScreensHost.Differs }]);
        Assert.False(host.Screens.Choice!.On);
    }

    [Fact]
    public async Task AHostWithAnOlderServer_SavesNothing_AndIsNotAskedAgain()
    {
        using var here = new SavedScreensOnHosts(_time);
        var (mine, host) = (Computer("mine"), Computer("host"));
        mine.Screens.Set(false);
        host.Old = true;
        here.Linked(Link(null, mine));
        here.Linked(Link("host", host));
        await UntilAsync(() => here.Hosts is [{ State: SavedScreensHost.Same }]);
    }

    private HostLink Link(string? host, FakeComputer computer)
    {
        TransportConfig config = host is null ? new LocalTransportConfig() : TransportConfig.Parse($"workspace://me@{host}:22")!;
        return new HostLink(SessionTransportRegistry.HostLinkPrefix + config.ConnectionKey, config, computer, ++_epoch);
    }

    private FakeComputer Computer(string name) => new(new RestartScreens(Path.Combine(_temp.Path, name, "screens"),
        Path.Combine(_temp.Path, name, RestartScreens.SettingsFileName), new UnprotectedTestKey(), () => PolicyAnswer.None, _time), Path.Combine(_temp.Path, name, "screens"));

    private static async Task UntilAsync(Func<bool> done)
    {
        using var hang = new CancellationTokenSource(TestTimeouts.Hang);
        while (!done()) await Task.Delay(10, hang.Token);
    }

    private sealed class FakeComputer(RestartScreens screens, string folder) : ISessionBridge
    {
        private int _asked;
        public RestartScreens Screens => screens;
        public int Asked => Volatile.Read(ref _asked);
        public volatile bool Fails, Old;
        public int Files => Directory.Exists(folder) ? Directory.GetFiles(folder, "*" + RestartScreens.Extension).Length : 0;
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public void SaveALine()
        {
            Assert.True(screens.Begin());
            screens.Save("p-1", "a line", 1);
            Assert.Equal(1, Files);
        }

        public void SayChanged() => NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs("savedScreens.changed", JsonDocument.Parse("{}").RootElement.Clone()));

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _asked);
            if (Fails) throw new IOException("cut");
            if (Old) return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "unknown method")));
            var kept = true;
            if (method == "savedScreens.set")
            {
                var p = JsonSerializer.SerializeToElement(@params);
                kept = screens.Set(p.GetProperty("on").GetBoolean(), p.GetProperty("at").GetInt64());
            }
            else Assert.Equal("savedScreens.get", method);
            var choice = screens.Choice;
            return Task.FromResult(new JsonRpcResponse(1L,
                JsonSerializer.SerializeToElement(new { kept, choice = choice is null ? null : new { on = choice.On, at = choice.At } }), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
