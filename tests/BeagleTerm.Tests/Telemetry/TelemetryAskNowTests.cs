using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Telemetry;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.TelemetryData;

/// <summary>
/// <c>askNow</c>: whether the question shows is the session server's word, asked only while it is open. When that
/// server says yes is tests/Statewalk/models/first-task-question.kdl.
/// </summary>
public sealed class TelemetryAskNowTests : IDisposable
{
    private sealed class Replies : IMessageTransport
    {
        public List<JsonElement> Sent { get; } = [];
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { lock (Sent) Sent.Add(JsonDocument.Parse(message).RootElement.Clone()); }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private readonly string _dir = TestTemp.CreateSubdirectory("telemetry-ask-now-").FullName;
    private readonly Replies _transport = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _handlers = [];
    private readonly TelemetryService _service;
    private TelemetryMessageHandler? _handler;

    public TelemetryAskNowTests()
    {
        _service = new TelemetryService(
            new TelemetryEnvironment { Available = true, VersionStamped = true, IsDefaultInstance = true, Url = "https://collector.example.com" },
            TelemetrySchemaTests.Facts, new TelemetryStore(_dir), new FakeTelemetryTransport(),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero)));
        _service.Initialize();
    }

    public void Dispose()
    {
        _handler?.Dispose();
        _service.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private void Start(Func<FirstTaskQuestion, CancellationToken, Task<bool>>? mayAsk)
    {
        _handler = new TelemetryMessageHandler(
            new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            () => _service, null, null, mayAsk);
        _handler.Register(_handlers.Add);
    }

    private async Task<JsonElement> Ask(string method, string payload = "{}")
    {
        await _handlers[method](JsonDocument.Parse(payload).RootElement.Clone()).WaitAsync(TestTimeouts.Hang);
        lock (_transport.Sent) return _transport.Sent.Last(m => m.GetProperty("type").GetString() is { } t && t.StartsWith(method, StringComparison.Ordinal)).GetProperty("payload");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileOpen_TheSessionServerDecides(bool may)
    {
        Start((q, _) => Task.FromResult(q.Open && may));
        var status = await Ask("telemetry:status");
        Assert.Equal("ask", status.GetProperty("mode").GetString());
        Assert.Equal(may, status.GetProperty("askNow").GetBoolean());
    }

    [Fact]
    public async Task WithNoSessionServerToAsk_NothingIsAsked()
    {
        Start(null);
        Assert.False((await Ask("telemetry:status")).GetProperty("askNow").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnceAnswered_ItIsNeverAskedAgain_NorTheServerAsked(bool allow)
    {
        var asked = 0;
        Start((_, _) => { asked++; return Task.FromResult(true); });
        _service.Decide(allow);
        Assert.False((await Ask("telemetry:status")).GetProperty("askNow").GetBoolean());
        Assert.Equal(0, asked);
    }

    /// <summary>
    /// A question the session server is asked is what makes it write its first-task file: a build without statistics, or a
    /// computer that turned them off, never asks it.
    /// </summary>
    [Fact]
    public async Task WhereStatisticsAreNotOffered_TheServerIsNeverAsked()
    {
        var release = new TelemetryEnvironment { Available = true, VersionStamped = true };
        foreach (var env in new[] { release with { Available = false }, release with { Switch = "off" }, release with { DoNotTrack = "1" }, release with { IsCi = true } })
        {
            var asked = 0;
            using var service = new TelemetryService(env, TelemetrySchemaTests.Facts, new TelemetryStore(_dir), new FakeTelemetryTransport());
            service.Initialize();
            using var handler = new TelemetryMessageHandler(new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                () => service, null, null, (_, _) => { asked++; return Task.FromResult(true); });
            var handlers = new Dictionary<string, Func<JsonElement, Task>>();
            handler.Register(handlers.Add);
            await handlers["telemetry:status"](JsonDocument.Parse("{}").RootElement.Clone()).WaitAsync(TestTimeouts.Hang);
            await handler.AnnounceAsync();
            Assert.Equal(0, asked);
        }
    }

    [Fact]
    public async Task OnceClosed_ItIsNotAskedAgain_AndThatIsNoAnswer()
    {
        Start((_, _) => Task.FromResult(true));
        Assert.True((await Ask("telemetry:status")).GetProperty("askNow").GetBoolean());
        await Ask("telemetry:close");
        var status = await Ask("telemetry:status");
        Assert.False(status.GetProperty("askNow").GetBoolean());
        Assert.Equal("ask", status.GetProperty("mode").GetString());
        Assert.True(status.GetProperty("closed").GetBoolean());
        Assert.Equal("on", (await Ask("telemetry:decide", """{ "allow": true }""")).GetProperty("mode").GetString());
    }

    /// <summary>One status is asked for before the first task and one after it; the server's words arrive in either order.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnceItMayBeAsked_AnOlderNoDoesNotHideIt(bool theNoArrivesLast)
    {
        var (before, no) = await StatusAskedFor();
        var (after, yes) = await StatusAskedFor();
        if (theNoArrivesLast) { await Say(yes, true, after); await Say(no, false, before); }
        else { await Say(no, false, before); await Say(yes, true, after); }
        lock (_transport.Sent) Assert.True(_transport.Sent[^1].GetProperty("payload").GetProperty("askNow").GetBoolean());
    }

    [Fact]
    public async Task StartedOver_AYesFromBeforeSaysNothing()
    {
        var (status, word) = await StatusAskedFor();
        await Ask("telemetry:e2eReset");
        await Say(word, true, status);
        lock (_transport.Sent) Assert.False(_transport.Sent[^1].GetProperty("payload").GetProperty("askNow").GetBoolean());
    }

    private readonly System.Threading.Channels.Channel<TaskCompletionSource<bool>> _words =
        System.Threading.Channels.Channel.CreateUnbounded<TaskCompletionSource<bool>>();

    /// <summary>A status that waits for the session server's word, which the test gives.</summary>
    private async Task<(Task Status, TaskCompletionSource<bool> Word)> StatusAskedFor()
    {
        if (_handler is null)
            Start((q, _) =>
            {
                if (q.StartOver) return Task.FromResult(false);
                var word = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _words.Writer.TryWrite(word);
                return word.Task;
            });
        var status = _handlers["telemetry:status"](JsonDocument.Parse("{}").RootElement.Clone());
        return (status, await _words.Reader.ReadAsync().AsTask().WaitAsync(TestTimeouts.Hang));
    }

    private static async Task Say(TaskCompletionSource<bool> word, bool may, Task status)
    {
        word.SetResult(may);
        await status.WaitAsync(TestTimeouts.Hang);
    }

    [Fact]
    public async Task AnAnswerGivenWhileTheServerIsAsked_IsNotUndoneByTheOlderStatus()
    {
        var word = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Start((_, _) => word.Task);
        var status = _handlers["telemetry:status"](JsonDocument.Parse("{}").RootElement.Clone());
        await Ask("telemetry:decide", """{ "allow": false }""");
        word.SetResult(true);
        await status.WaitAsync(TestTimeouts.Hang);
        lock (_transport.Sent)
        {
            var last = _transport.Sent[^1].GetProperty("payload");
            Assert.Equal("off", last.GetProperty("mode").GetString());
            Assert.False(last.GetProperty("askNow").GetBoolean());
        }
    }
}
