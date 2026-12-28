using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Telemetry;
using BeagleTerm.SessionServer;
using BeagleTerm.Telemetry;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.TelemetryData;

/// <summary>
/// A packaged build while <see cref="UsageStatistics.Available"/> is false: nothing is asked, shown,
/// counted, stored or sent, whatever an earlier build left on disk. The day the switch is turned on,
/// <see cref="TheSwitchIsOff"/> fails first, and this file's premise goes with it.
/// </summary>
public sealed class UsageStatisticsWithheldTests : IDisposable
{
    // As a packaged release sees itself; Available is left at the product's own value on purpose.
    private static readonly TelemetryEnvironment Packaged = new()
    {
        VersionStamped = true, IsDefaultInstance = true, Url = "https://collector.example.com",
    };

    private sealed class Replies : IMessageTransport
    {
        public List<JsonElement> Sent { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Sent.Add(JsonDocument.Parse(message).RootElement.Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private readonly string _dir = TestTemp.CreateSubdirectory("telemetry-withheld-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeTelemetryTransport _net = new();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private TelemetryService Make(TelemetryEnvironment env, string dir)
    {
        var s = new TelemetryService(env, TelemetrySchemaTests.Facts, new TelemetryStore(dir), _net, _time);
        s.Initialize();
        return s;
    }

    private static SortedDictionary<string, string> Files(string dir) => new(
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f), f => Convert.ToBase64String(File.ReadAllBytes(f))),
        StringComparer.Ordinal);

    /// <summary>Everything a window, a page or a crash can do to the service.</summary>
    private async Task UseEverythingAsync(TelemetryService s)
    {
        s.Start();
        s.Count("session.local");
        s.Time("connect.local", TimeSpan.FromSeconds(1));
        s.Error(new InvalidOperationException("x"));
        s.RecordStartupOnce(TimeSpan.FromSeconds(1));
        s.RecordCrash(new InvalidOperationException("x"));
        s.Decide(true);
        s.Decide(false);
        s.ResetInstallId();
        s.ResetForE2e();
        await s.DeleteMyDataAsync(CancellationToken.None);
        Assert.Equal(TelemetryService.FeedbackOutcome.NoCollector,
            await s.SendFeedbackAsync(new JsonObject { ["text"] = "hi" }, CancellationToken.None));
        _time.Advance(TimeSpan.FromDays(2));
        await s.TickAsync(CancellationToken.None);
        await s.SendQueuedAsync(CancellationToken.None);
        s.Dispose();
    }

    [Fact]
    public void TheSwitchIsOff() => Assert.False(UsageStatistics.Available);

    public static TheoryData<string> Environments => new() { "plain", "dry-run", "on", "named-instance", "e2e-hook", "unstamped" };

    private static TelemetryEnvironment Env(string kind) => kind switch
    {
        "dry-run" => Packaged with { Switch = "dry-run" },
        "on" => Packaged with { Switch = "on" },
        "unstamped" => Packaged with { VersionStamped = false, Switch = "dry-run" },
        "named-instance" => Packaged with { IsDefaultInstance = false },
        "e2e-hook" => Packaged with { IsDefaultInstance = false, E2eHook = true, Switch = "dry-run" },
        _ => Packaged,
    };

    [Theory]
    [MemberData(nameof(Environments))]
    public async Task AFreshInstallAsksNothingAndWritesNothing(string env)
    {
        var dir = Path.Combine(_dir, "never-made");
        var s = Make(Env(env), dir);
        Assert.Equal("disabled", s.Status()["mode"]);
        Assert.Equal("unavailable", s.Status()["reason"]);
        Assert.False(s.Decision.Recording);

        await UseEverythingAsync(s);

        Assert.Empty(s.RecentErrors());
        Assert.Empty(_net.Calls);
        Assert.False(Directory.Exists(dir));
    }

    [Theory]
    [InlineData(true, "plain")]
    [InlineData(false, "plain")]
    [InlineData(true, "e2e-hook")]
    public async Task AnAnswerFromAnEarlierBuildIsKeptByteForByteAndNotActedOn(bool allowed, string env)
    {
        // An earlier build that did ask: answered, used for a day, a finished day still queued.
        var before = Make(Packaged with { Available = true, Url = null }, _dir);
        before.Decide(allowed);
        before.Count("session.local");
        before.Dispose();
        if (allowed) new TelemetryStore(_dir).Enqueue(new DateOnly(2026, 12, 10), new JsonObject { ["schema"] = 1 });
        var files = Files(_dir);
        Assert.Contains("state.json", files.Keys);

        var s = Make(Env(env), _dir);
        Assert.Equal("unavailable", s.Status()["reason"]);
        Assert.Null(s.Status()["installId"]);
        await UseEverythingAsync(s);

        Assert.Empty(_net.Calls);
        Assert.Equal(files, Files(_dir));

        // Offered again later: the answer still stands.
        var later = Make(Packaged with { Available = true, Url = null }, _dir);
        Assert.Equal(allowed ? TelemetryMode.On : TelemetryMode.Off, later.Decision.Mode);
    }

    [Theory]
    [InlineData("telemetry:decide")]
    [InlineData("telemetry:close")]
    [InlineData("telemetry:preview")]
    [InlineData("telemetry:log")]
    [InlineData("telemetry:delete")]
    [InlineData("telemetry:resetId")]
    [InlineData("telemetry:e2eReset")]
    public async Task ThePageIsRefused(string method)
    {
        var dir = Path.Combine(_dir, "never-made");
        var transport = new Replies();
        var service = Make(Packaged, dir);
        using var handler = new TelemetryMessageHandler(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            () => service, null, _ => throw new InvalidOperationException("the daemon must not be asked"));
        var handlers = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register(handlers.Add);

        await handlers[method](JsonDocument.Parse("""{ "allow": true, "correlationId": "c1" }""").RootElement.Clone());

        var reply = Assert.Single(transport.Sent);
        Assert.Equal(method + ":error", reply.GetProperty("type").GetString());
        Assert.Equal("c1", reply.GetProperty("payload").GetProperty("correlationId").GetString());
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void TheSessionServerCountsNothing()
    {
        var withheld = new TelemetryRpcHandler();
        withheld.NoteError(new InvalidOperationException("x"));
        Assert.True(withheld.Tally.Snapshot().IsEmpty);

        var offered = new TelemetryRpcHandler(available: true);
        offered.NoteError(new InvalidOperationException("x"));
        Assert.False(offered.Tally.Snapshot().IsEmpty);
    }
}
