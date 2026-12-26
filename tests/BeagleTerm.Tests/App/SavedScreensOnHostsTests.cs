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

    /// <summary>Nobody knows its age, so the server's answer has none.</summary>
    [Fact]
    public async Task AnOffWrittenByHand_IsToldToo()
    {
        using var here = new SavedScreensOnHosts(_time);
        var (mine, host) = (Computer("mine"), Computer("host"));
        Directory.CreateDirectory(Path.GetDirectoryName(mine.SettingsPath)!);
        File.WriteAllText(mine.SettingsPath, """{"On":false}""");
        host.SaveALine();
        here.Linked(Link(null, mine));
        here.Linked(Link("host", host));
        await UntilAsync(() => here.Hosts is [{ State: SavedScreensHost.Same }]);
        Assert.Equal(0, host.Files);
        Assert.False(host.Screens.Asked.Choice!.On);
    }

    [Fact]
    public async Task WhereNobodyChose_NothingIsTold()
    {
        using var here = new SavedScreensOnHosts(_time);
        var host = Computer("host");
        here.Linked(Link(null, Computer("mine")));
        here.Linked(Link("host", host));
        await UntilAsync(() => here.Hosts is [{ State: SavedScreensHost.Same }]);
        Assert.Null(host.Screens.Asked.Choice);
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
        // Its clock is an hour ahead.
        other.Time.Advance(TimeSpan.FromHours(1));
        other.Screens.Set(true);
        other.Time.Advance(TimeSpan.FromMinutes(1));
        _time.Advance(TimeSpan.FromMinutes(1));
        mine.Screens.Set(false);
        using var here = new SavedScreensOnHosts(_time);
        here.Linked(Link(null, mine));
        here.Linked(Link("host", host));
        await UntilAsync(() => host.Screens.Asked.Choice is { On: false });

        using var there = new SavedScreensOnHosts(_time);
        there.Linked(Link(null, other));
        there.Linked(Link("host", host));
        await UntilAsync(() => there.Hosts is [{ State: SavedScreensHost.Differs }]);
        Assert.False(host.Screens.Asked.Choice!.On);

        // Turned on there again: the first computer's window hears it from the host.
        await UntilAsync(() => here.Hosts is [{ State: SavedScreensHost.Same }]);
        mine.Time.Advance(TimeSpan.FromMinutes(1));
        host.Time.Advance(TimeSpan.FromMinutes(1));
        host.Screens.Set(true);
        host.SayChanged();
        await UntilAsync(() => here.Hosts is [{ State: SavedScreensHost.Differs }]);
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
        var asked = host.Asked;
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(RetriedPass.LastRetry);
            await Task.Delay(20);
        }
        Assert.Equal(asked, host.Asked);
    }

    /// <summary>The answer to an earlier choice says nothing about the one made since.</summary>
    [Fact]
    public async Task AnAnswerThatCameLate_DoesNotConfirmTheChoiceMadeSince()
    {
        using var here = new SavedScreensOnHosts(_time);
        var (mine, host) = (Computer("mine"), Computer("host"));
        mine.Screens.Set(true);
        var held = host.Held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        here.Linked(Link(null, mine));
        here.Linked(Link("host", host));
        await UntilAsync(() => host.Asked == 1);

        mine.Screens.Set(false);
        host.Fails = true;
        mine.SayChanged();
        host.Held = null;
        held.SetResult();
        await UntilAsync(() => host.Asked == 2);
        Assert.Equal([new SavedScreensHost("host", SavedScreensHost.Waiting)], here.Hosts);
    }

    [Fact]
    public async Task WhileThisComputersOwnChoiceCannotBeRead_TheHostIsNotConfirmed()
    {
        using var here = new SavedScreensOnHosts(_time);
        var (mine, host) = (Computer("mine"), Computer("host"));
        mine.Screens.Set(false);
        var written = File.ReadAllText(mine.SettingsPath);
        File.WriteAllText(mine.SettingsPath, "{");
        host.SaveALine();
        here.Linked(Link(null, mine));
        here.Linked(Link("host", host));
        await UntilAsync(() => mine.Answered > 0);
        Assert.Equal([new SavedScreensHost("host", SavedScreensHost.Waiting)], here.Hosts);
        File.WriteAllText(mine.SettingsPath, written);
        await UntilAsync(() =>
        {
            _time.Advance(RetriedPass.FirstRetry);
            return host.Files == 0;
        });
    }

    [Fact]
    public async Task AHostThatCannotReadItsOwnChoice_IsAskedAgain_AlsoWhereNobodyChoseHere()
    {
        using var here = new SavedScreensOnHosts(_time);
        var host = Computer("host");
        host.Screens.Set(false);
        var written = File.ReadAllText(host.SettingsPath);
        File.WriteAllText(host.SettingsPath, "{");
        here.Linked(Link(null, Computer("mine")));
        here.Linked(Link("host", host));
        await UntilAsync(() => host.Answered > 0);
        Assert.Equal([new SavedScreensHost("host", SavedScreensHost.Waiting)], here.Hosts);
        File.WriteAllText(host.SettingsPath, written);
        await UntilAsync(() =>
        {
            _time.Advance(RetriedPass.FirstRetry);
            return here.Hosts is [{ State: SavedScreensHost.Differs }];
        });
    }

    private HostLink Link(string? host, FakeComputer computer)
    {
        TransportConfig config = host is null ? new LocalTransportConfig() : TransportConfig.Parse($"workspace://me@{host}:22")!;
        return new HostLink(SessionTransportRegistry.HostLinkPrefix + config.ConnectionKey, config, computer, ++_epoch);
    }

    private FakeComputer Computer(string name)
    {
        var time = new FakeTimeProvider(_time.GetUtcNow());
        return new(time, Path.Combine(_temp.Path, name));
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        using var hang = new CancellationTokenSource(TestTimeouts.Hang);
        while (!done()) await Task.Delay(10, hang.Token);
    }

    /// <summary>As the real wire: a null is left out.</summary>
    private static readonly JsonSerializerOptions Wire = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A computer with a clock of its own.</summary>
    private sealed class FakeComputer(FakeTimeProvider time, string root) : ISessionBridge
    {
        private readonly string folder = Path.Combine(root, "screens");
        private readonly RestartScreens screens = new(Path.Combine(root, "screens"), Path.Combine(root, RestartScreens.SettingsFileName),
            new UnprotectedTestKey(), () => PolicyAnswer.None, time);
        private int _asked, _answered;
        public FakeTimeProvider Time => time;
        public string SettingsPath => Path.Combine(root, RestartScreens.SettingsFileName);
        public RestartScreens Screens => screens;
        /// <summary>The answers wait for this.</summary>
        public volatile TaskCompletionSource? Held;
        public int Asked => Volatile.Read(ref _asked);
        /// <summary>Its files are closed again.</summary>
        public int Answered => Volatile.Read(ref _answered);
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

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var (fails, held) = (Fails, Held);
            Interlocked.Increment(ref _asked);
            if (held is not null) await held.Task.WaitAsync(ct);
            if (fails) throw new IOException("cut");
            if (Old) return new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "unknown method"));
            var kept = true;
            if (method == "savedScreens.set")
            {
                var p = JsonSerializer.SerializeToElement(@params, Wire);
                kept = screens.Take(new(p.GetProperty("on").GetBoolean(), p.GetProperty("by").GetString()!, p.GetProperty("at").GetInt64()),
                    p.TryGetProperty("age", out var age) ? age.GetInt64() : null);
            }
            else Assert.Equal("savedScreens.get", method);
            var asked = screens.Asked;
            Interlocked.Increment(ref _answered);
            return new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(new
            {
                kept, unreadable = asked.Unreadable,
                choice = asked.Choice is { } c ? new { on = c.On, by = c.By, at = c.At, age = asked.Age } : null,
            }, Wire), null);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
