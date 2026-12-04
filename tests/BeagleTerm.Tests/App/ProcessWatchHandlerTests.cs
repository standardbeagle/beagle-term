using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Live process metrics are read on the host that listed the processes, and a watch belongs to the
/// one table that asked for it. Both used to be false: every pid was resolved with the GUI
/// machine's own process table, in one shared watch set that any table could clear.
/// </summary>
public sealed class ProcessWatchHandlerTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly RecordingTransport _transport = new();
    private readonly ConcurrentDictionary<string, FakeHost> _hosts = new();
    private readonly ProcessWatchHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public ProcessWatchHandlerTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _handler = new ProcessWatchHandler(sender,
            sessionManagerId => Task.FromResult<ISessionBridge?>(
                sessionManagerId is not null && _hosts.TryGetValue(sessionManagerId, out var host) ? host : null),
            TimeSpan.FromMilliseconds(10));
        _handler.Register((type, handler) => _routes[type] = handler);
    }

    public void Dispose() => _handler.Dispose();

    private Task Send(string type, string json) => _routes[type](JsonDocument.Parse(json).RootElement);

    [Fact]
    public async Task EachWatchSamplesItsOwnSessionsHost_AndStampsItsUpdates()
    {
        var local = _hosts["sm-local"] = new FakeHost("local-proc");
        var remote = _hosts["sm-ssh"] = new FakeHost("remote-proc");

        await Send("process:watch", """{ "watchId": "w-local", "pids": [100], "sessionManagerId": "sm-local" }""");
        await Send("process:watch", """{ "watchId": "w-ssh", "pids": [100], "sessionManagerId": "sm-ssh" }""");

        var localUpdate = await _transport.WaitForAsync("process:updated", p => Text(p, "watchId") == "w-local", Bound);
        var remoteUpdate = await _transport.WaitForAsync("process:updated", p => Text(p, "watchId") == "w-ssh", Bound);

        // The same pid, two hosts, two different processes: neither watch saw the other's.
        Assert.Equal("local-proc", Text(localUpdate, "processName"));
        Assert.Equal("remote-proc", Text(remoteUpdate, "processName"));
        Assert.All(local.Requests, r => Assert.Equal(ProcessInfoCapabilityMethods.Sample, r));
        Assert.NotEmpty(remote.Requests);
    }

    /// <summary>
    /// A watch that names its session as <c>sessionId</c> samples that session's host. Only
    /// <c>sessionManagerId</c> was read, so it sampled the LOCAL host's process table instead.
    /// </summary>
    [Fact]
    public async Task AWatchNamingItsSessionAsSessionId_SamplesThatHost()
    {
        _hosts["sm-ssh"] = new FakeHost("remote-proc");

        await Send("process:watch", """{ "watchId": "w", "pids": [100], "sessionId": "sm-ssh" }""");

        var update = await _transport.WaitForAsync("process:updated", p => Text(p, "watchId") == "w", Bound);
        Assert.Equal("remote-proc", Text(update, "processName"));
    }

    [Fact]
    public async Task UnwatchingOneTable_LeavesTheOthersWatchRunning()
    {
        var host = _hosts["sm"] = new FakeHost("proc");
        await Send("process:watch", """{ "watchId": "table-a", "pids": [1], "sessionManagerId": "sm" }""");
        await Send("process:watch", """{ "watchId": "table-b", "pids": [2], "sessionManagerId": "sm" }""");
        await host.WaitForSampleOfAsync(2, Bound);

        await Send("process:unwatch", """{ "watchId": "table-a" }""");

        Assert.Equal(1, _handler.WatchCount);
        // Still sampled after the other table left.
        await host.WaitForSampleOfAsync(2, Bound);
        await host.WaitForSampleOfAsync(2, Bound);
    }

    [Fact]
    public async Task AWatchWhoseProcessesAllExited_EndsItself_AndSaysWhichExited()
    {
        _hosts["sm"] = new FakeHost("proc") { Exited = { 7 } };
        await Send("process:watch", """{ "watchId": "w", "pids": [7], "sessionManagerId": "sm" }""");

        var exited = await _transport.WaitForAsync("process:exited", p => Text(p, "watchId") == "w", Bound);

        Assert.Equal(7, exited.GetProperty("pid").GetInt32());
        await WaitUntilAsync(() => _handler.WatchCount == 0);
    }

    [Fact]
    public async Task AHostThatCannotBeSampled_EndsTheWatchWithAnError_NotSilence()
    {
        // No bridge registered for this session manager.
        await Send("process:watch", """{ "watchId": "w", "pids": [1], "sessionManagerId": "sm-gone" }""");

        var error = await _transport.WaitForAsync("process:watchError", p => Text(p, "watchId") == "w", Bound);

        Assert.Contains("not connected", Text(error, "error"));
        await WaitUntilAsync(() => _handler.WatchCount == 0);
    }

    [Fact]
    public async Task ABridgeFault_IsReportedWithoutItsInternals()
    {
        _hosts["sm"] = new FakeHost("proc") { Fault = new IOException("pipe /run/secret/daemon.sock broke") };
        await Send("process:watch", """{ "watchId": "w", "pids": [1], "sessionManagerId": "sm" }""");

        var error = await _transport.WaitForAsync("process:watchError", p => Text(p, "watchId") == "w", Bound);

        Assert.DoesNotContain("secret", Text(error, "error"));
    }

    [Fact]
    public void CpuIsARateOverTheHostsOwnClock_AndNeedsTwoReadings()
    {
        var state = new ProcessWatchState([5, 6]);

        var first = state.Apply(new ProcessSampleResponse(1_000,
            [new ProcessSample(5, "a", 100, 10_000_000, 3, 9), new ProcessSample(99, "not-watched", 1, 1, 1, 1)], []));
        // 250ms of CPU over 500ms of host time, however long the reply took to arrive.
        var second = state.Apply(new ProcessSampleResponse(1_500, [new ProcessSample(5, "a", 350, 10_000_000, 3, 9)], [6]));
        var unchanged = state.Apply(new ProcessSampleResponse(2_000, [new ProcessSample(5, "a", 600, 10_000_100, 3, 9)], []));

        Assert.Empty(first.Updates);
        var update = Assert.Single(second.Updates);
        Assert.Equal(50, update.CpuPercent);
        Assert.Equal([6], second.Exited);
        Assert.Equal([5], state.Pids);
        // Same rate, same memory to within the threshold: nothing worth a message.
        Assert.Empty(unchanged.Updates);
    }

    [Fact]
    public void AProcessWhoseCpuTimeIsWithheld_StillReportsMemory_WithNoCpuFigure()
    {
        var state = new ProcessWatchState([5]);

        var update = Assert.Single(state.Apply(
            new ProcessSampleResponse(1_000, [new ProcessSample(5, "a", null, 4_000_000, 1, 1)], [])).Updates);

        Assert.Null(update.CpuPercent);
        Assert.Equal(4_000_000, update.WorkingSet);
    }

    [Fact]
    public void TheHostSamplesItsOwnProcessTable()
    {
        var response = ProcessInfoRpcHandler.Sample([Environment.ProcessId, int.MaxValue - 7]);

        var self = Assert.Single(response.Processes);
        Assert.Equal(Environment.ProcessId, self.Pid);
        Assert.False(string.IsNullOrEmpty(self.Name));
        Assert.True(self.WorkingSet > 0);
        Assert.Equal([int.MaxValue - 7], response.Exited);
    }

    private static string? Text(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Bound);
        while (!condition())
            await Task.Delay(10, deadline.Token);
    }

    /// <summary>A session host: answers <c>procinfo.sample</c> with one process per requested pid.</summary>
    private sealed class FakeHost(string processName) : ISessionBridge
    {
        private readonly ConcurrentQueue<string> _requests = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _waiters = new();
        private long _clock;

        public HashSet<int> Exited { get; } = [];
        public Exception? Fault { get; init; }
        public string[] Requests => _requests.ToArray();
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        /// <summary>Completes on the NEXT sample that names <paramref name="pid"/>.</summary>
        public Task WaitForSampleOfAsync(int pid, TimeSpan bound)
        {
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters[pid] = waiter;
            return waiter.Task.WaitAsync(bound);
        }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _requests.Enqueue(method);
            if (Fault is not null) throw Fault;
            var pids = ((ProcessSampleRequest)@params!).Pids;
            var now = Interlocked.Add(ref _clock, 100);
            var response = new ProcessSampleResponse(now,
                [.. pids.Where(p => !Exited.Contains(p)).Select(p => new ProcessSample(p, processName, now / 2.0, 1_000_000, 1, 1))],
                [.. pids.Where(Exited.Contains)]);
            foreach (var pid in pids)
                if (_waiters.TryRemove(pid, out var waiter)) waiter.TrySetResult();
            return Task.FromResult(new JsonRpcResponse(1, JsonSerializer.SerializeToElement(response), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }

        public void Send(string message) => _messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        /// <summary>The first message of <paramref name="type"/> whose payload matches, waiting for it if need be.</summary>
        public async Task<JsonElement> WaitForAsync(string type, Func<JsonElement, bool> match, TimeSpan bound)
        {
            using var deadline = new CancellationTokenSource(bound);
            while (true)
            {
                foreach (var raw in _messages)
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.GetProperty("type").GetString() != type) continue;
                    var payload = doc.RootElement.GetProperty("payload");
                    if (match(payload)) return payload.Clone();
                }
                await Task.Delay(10, deadline.Token);
            }
        }
    }
}
