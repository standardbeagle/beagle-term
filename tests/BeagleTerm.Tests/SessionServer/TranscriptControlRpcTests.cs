using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

public sealed class TranscriptControlRpcTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagle-transcript-rpc-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("load")]
    [InlineData("close")]
    public async Task SaturatedQueue_ReportsRpcError_AndRetainsExitedJournal(string scenario)
    {
        await using (var seed = new TranscriptStore(_root))
            seed.Begin("console", "block", new TranscriptHeader());
        await using var store = new TranscriptStore(_root, queueCapacity: 2);
        await using var acp = new AcpRpcHandler(new(), store);
        var journal = (AgentSessionJournal)typeof(AcpRpcHandler)
            .GetField("_journal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(acp)!;
        if (scenario == "close")
        {
            journal.Register("agent", "client", "agent", null);
            await store.FlushAsync();
        }
        using var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        if (scenario == "close") journal.Attach("agent", client.Id);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.UpdateHeader("console", "block", header =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return header;
        });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            store.Append("console", "block", "one");
            store.Append("console", "block", "two");
            var method = scenario == "load" ? "process.transcript" : "acp.close";
            var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(41, method, new
            {
                processId = "missing", sessionId = "agent", cwd = _root,
                command = "\"" + Path.Combine(_root, "nonexistent-agent") + "\""
            }))!;
            IRpcHandler handler = scenario == "load" ? new ProcessRpcHandler(new(), new(), store) : acp;
            await handler.HandleAsync(method, client, request, CancellationToken.None);
            using var response = JsonDocument.Parse(output.ToArray());
            Assert.Equal(41, response.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(JsonRpcProtocol.InternalError, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("Internal error", response.RootElement.GetProperty("error").GetProperty("message").GetString());
            Assert.False(response.RootElement.TryGetProperty("result", out _));
            if (scenario != "load")
            {
                Assert.True(journal.TryGet("agent", out var retained));
                Assert.NotNull(retained.ExitedAt);
            }
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaturatedQueue_FailedCreateRollsBackWithoutTranscriptWrites(bool recovered)
    {
        await using (var seed = new TranscriptStore(_root))
        {
            seed.Begin("console", "block", new TranscriptHeader());
            if (recovered)
                seed.Reset("acp", "agent", new TranscriptHeader
                {
                    Command = "original-agent", Cwd = _root,
                    DaemonInstanceId = "previous-daemon", AgentSessionId = "provider-session",
                }, [JsonRpcProtocol.SerializeNotification("acp.delta", new { sessionId = "agent", content = "original-transcript" })]);
        }
        await using var store = new TranscriptStore(_root, queueCapacity: 2);
        await using var acp = new AcpRpcHandler(new(), store);
        var journal = (AgentSessionJournal)typeof(AcpRpcHandler)
            .GetField("_journal", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(acp)!;
        using var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var previous = recovered ? journal.Attach("agent", client.Id) : null;
        if (recovered) Assert.NotNull(previous);
        var before = previous?.Summarize();
        var path = store.PathFor("acp", "agent");
        var original = recovered ? await File.ReadAllBytesAsync(path) : null;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.UpdateHeader("console", "block", header =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return header;
        });
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            store.Append("console", "block", "one");
            store.Append("console", "block", "two");
            Assert.Throws<InvalidOperationException>(() => store.Begin("console", "capacity-probe", new TranscriptHeader()));
            var missingCommand = Path.Combine(_root, "nonexistent-agent");
            var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(41, "acp.create", new
            {
                sessionId = "agent", cwd = _root, command = "\"" + missingCommand + "\"",
                resumeAgentSessionId = recovered ? "provider-session" : null,
            }))!;

            await acp.HandleAsync("acp.create", client, request, CancellationToken.None);

            using var response = JsonDocument.Parse(output.ToArray());
            Assert.Equal(41, response.RootElement.GetProperty("id").GetInt32());
            var error = response.RootElement.GetProperty("error");
            Assert.Equal(JsonRpcProtocol.InternalError, error.GetProperty("code").GetInt32());
            Assert.Contains(missingCommand, error.GetProperty("message").GetString());
            Assert.Contains("was not found", error.GetProperty("message").GetString());
            Assert.False(response.RootElement.TryGetProperty("result", out _));
            Assert.False(acp.IsAnnouncedForTest("agent"));
            if (recovered)
            {
                Assert.True(journal.TryGet("agent", out var retained));
                Assert.Same(previous, retained);
                Assert.Equal(before, (AgentSessionSummary?)retained.Summarize());
                Assert.Equal(client.Id, retained.OwnerClientId);
            }
            else
            {
                Assert.False(journal.TryGet("agent", out _));
                Assert.Empty(journal.List());
            }
            // Rollback needs no queue slot, and must not displace the queued writes.
            Assert.Throws<InvalidOperationException>(() => store.Begin("console", "capacity-probe", new TranscriptHeader()));
        }
        finally
        {
            release.Set();
            await store.DisposeAsync();
        }
        // Inspect after the writer has drained: a deferred reset/delete must also be detected.
        if (recovered) Assert.Equal(original, await File.ReadAllBytesAsync(path));
        else Assert.False(File.Exists(path));
    }
}
