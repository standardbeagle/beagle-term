using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// Drives the BeagleTerm daemon for statewalk. It hosts the daemon's own handlers in this process and sends them the
/// JSON-RPC requests <c>bctl</c> and the MCP tools send, each reset on a fresh test clock and a fresh temp directory.
/// Nothing here opens a socket (the live upgrades of Upgrade/ bind their own), reads the user's configuration or reaches a
/// running daemon, so the user's own terminals and fleet are never touched. The model's fixture picks the driver, which
/// names it (<see cref="Fixtures"/>); what a driver hosts, sends and observes is in its own summary. With an argument
/// (<c>domain</c>) the drivers are those of that layer, which call the type that holds the rule and send no request.
/// </summary>
static class Program
{
    /// <summary>The exit code when a driver names no fixture, shares one or cannot be made: a mistake in this assembly, said in one line.</summary>
    private const int BadDriver = 3;

    /// <summary>The exit code when the last scenario's driver could not clean up after itself: said with its stack, and no crash.</summary>
    private const int CleanUpFailed = 4;

    static async Task<int> Main(string[] args)
    {
        if (args is [SecondProcess.Mode, ..]) return await SecondProcess.RunAsync(args);
        if (args is [SmartCdHandoverDriver.AdopterMode, var record]) return SmartCdHandoverDriver.RunAdopter(record);
        // Before any daemon type loads: its log, its instance and its path settings are this run's own, so
        // nothing reads or writes the user's ~/.beagle-term or ~/.config/beagleterm.
        var scratch = Directory.CreateTempSubdirectory("fleet-statewalk-").FullName;
        Environment.SetEnvironmentVariable("BEAGLE_SERVER_LOG", Path.Combine(scratch, "server.log"));
        Environment.SetEnvironmentVariable("BEAGLE_DEBUG_LOG_DIR", Path.Combine(scratch, "debug"));
        Environment.SetEnvironmentVariable("BEAGLE_PATHS_FILE", Path.Combine(scratch, "no-paths.conf"));
        Environment.SetEnvironmentVariable("BEAGLETERM_INSTANCE", "statewalk");
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        IScenarioDriver? driver = null;
        string? line;
        var exit = 0;
        try
        {
            // Only this call: anything else that goes wrong here is a crash, and aborts.
            try { Fixtures.Find(args.FirstOrDefault()); }
            catch (InvalidOperationException e)
            {
                Console.Error.WriteLine($"driver: {e.Message}");
                return BadDriver;
            }

            while ((line = await input.ReadLineAsync()) != null)
            {
                if (line.Trim().Length == 0) continue;
                Request? request;
                try { request = JsonSerializer.Deserialize<Request>(line, Protocol.Json); }
                catch (JsonException e)
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(Reply.Fault($"not a request: {e.Message}"), Protocol.Json));
                    continue;
                }
                if (request == null) continue;
                Reply reply;
                try
                {
                    switch (request.Op)
                    {
                        case "hello":
                            reply = request.Protocol == Protocol.Version
                                ? new Reply { Result = "ok", Driver = "beagleterm-daemon", Adapters = ["rpc"], Capabilities = ["clock"] }
                                : Reply.Fault($"this driver speaks protocol {Protocol.Version}, not {request.Protocol}");
                            break;
                        case "reset":
                            driver?.Dispose();
                            driver = Fixtures.Make(request.Fixture, scratch);
                            reply = driver is null ? Reply.Fault($"no driver names the fixture '{request.Fixture}'")
                                : await driver.StartAsync() ?? Reply.Ok();
                            break;
                        case "perform":
                        case "advance":
                            reply = driver is null ? Reply.Fault("no reset yet") : await driver.PerformAsync(request);
                            break;
                        case "observe":
                            reply = driver is null ? Reply.Fault("no reset yet") : await driver.ObserveAsync(request.Machine!, request.Instance!);
                            break;
                        case "bye":
                            reply = Reply.Ok();
                            break;
                        default:
                            reply = Reply.Fault($"unknown op '{request.Op}'");
                            break;
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"driver: {request.Op} failed: {e}");
                    reply = Reply.Fault($"{request.Op}: {e.GetType().Name}: {e.Message}");
                }
                // What the step showed after an actor was held to the end of its park is not the product's doing.
                if (request.Op is "perform" or "advance" or "observe" && SeamControl.Fault is { } neverLetGo) reply = Reply.Fault(neverLetGo);
                await output.WriteLineAsync(JsonSerializer.Serialize(reply with { Id = request.Id }, Protocol.Json));
                if (request.Op == "bye") break;
            }
        }
        finally
        {
            try { driver?.Dispose(); }
            catch (Exception e)
            {
                Console.Error.WriteLine($"driver: the final clean-up failed: {e}");
                exit = CleanUpFailed;
            }
            try { Directory.Delete(scratch, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return exit;
    }
}

interface IScenarioDriver : IDisposable
{
    /// <summary>Puts the hosted daemon in the fixture's state; a reply only when it could not.</summary>
    Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    Task<Reply> PerformAsync(Request request);
    Task<Reply> ObserveAsync(string machine, string instance);
}

/// <summary>
/// One connection to the hosted handler, as the daemon sees a client: a <see cref="ServerClient"/> whose
/// replies are written to memory, from which <see cref="Rpc.CallAsync"/> picks the reply to its request.
/// </summary>
sealed class Peer
{
    private readonly ReplySink _sink = new();
    public ServerClient Client { get; }

    /// <param name="clients">The daemon's client table to register in, for a handler that looks other clients up
    /// (who holds a terminal, whether a caller is a window); null for one that does not.</param>
    public Peer(System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>? clients = null)
    {
        Client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(_sink, new UTF8Encoding(false)) { AutoFlush = true });
        if (clients is null) return;
        clients[Client.Id] = Client;
        Client.Callers = new CallerDirectory(clients);
    }

    public JsonElement? Reply(int id) => _sink.Reply(id);

    /// <summary>The last notification of <paramref name="method"/>.</summary>
    public JsonElement? Told(string method) => _sink.Told(method);

    /// <summary>The notifications it was sent, in order.</summary>
    public IReadOnlyList<JsonElement> Notices => _sink.Notices;

    /// <summary>Completes when the daemon has written another whole frame. Take it before looking for a reply, so one
    /// written in between is not waited for.</summary>
    public Task NextFrame => _sink.NextFrame;

    /// <summary>What the daemon writes, cut into frames as it arrives; each frame is parsed once.</summary>
    private sealed class ReplySink : Stream
    {
        private readonly object _gate = new();
        private readonly List<byte> _partial = [];
        private readonly Dictionary<int, JsonElement> _replies = [];
        private readonly List<JsonElement> _notices = [];
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task NextFrame { get { lock (_gate) return _next.Task; } }
        public IReadOnlyList<JsonElement> Notices { get { lock (_gate) return [.. _notices]; } }
        public JsonElement? Told(string method)
        {
            lock (_gate)
            {
                var last = _notices.FindLastIndex(n => n.GetProperty("method").GetString() == method);
                return last < 0 ? null : _notices[last];
            }
        }
        public JsonElement? Reply(int id) { lock (_gate) return _replies.TryGetValue(id, out var frame) ? frame : null; }

        private void Take(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                var framed = false;
                for (int end; (end = bytes.IndexOf((byte)'\n')) >= 0; bytes = bytes[(end + 1)..])
                {
                    _partial.AddRange(bytes[..end]);
                    if (_partial.Count > 0)
                    {
                        var frame = JsonSerializer.Deserialize<JsonElement>(_partial.ToArray());
                        if (frame.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number) _replies.TryAdd(i.GetInt32(), frame);
                        else if (frame.TryGetProperty("method", out _)) _notices.Add(frame);
                        framed = true;
                    }
                    _partial.Clear();
                }
                _partial.AddRange(bytes);
                if (!framed) return;
                _next.SetResult();
                _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Take(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => Take(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Take(buffer.Span); return ValueTask.CompletedTask; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }
}

static class Rpc
{
    private static int s_id;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    /// <summary>Sends one JSON-RPC request to the handler as <paramref name="peer"/> and returns its reply frame.</summary>
    public static async Task<JsonElement> CallAsync(RpcHandlerBase handler, Peer peer, string method, JsonObject args,
        CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref s_id);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, args))
            ?? throw new InvalidOperationException($"{method}: not a request");
        var handled = handler.HandleAsync(method, peer.Client, request, ct);
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var next = peer.NextFrame;
            if (peer.Reply(id) is { } hit) { await handled.WaitAsync(Bound); return hit; }
            if (handled.IsFaulted) await handled;
            // Its connection went while it was served: nobody is answered.
            if (handled.IsCompleted && ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"no reply to {method}");
            // The reply ends the wait; the delay is for the ends that write nothing (a fault, a connection that went).
            await Task.WhenAny(next, Task.Delay(5));
        }
    }

    /// <summary>A refusal: the error's <c>data.reason</c>, which is the fleet RPCs' refusal code.</summary>
    public static Reply? Refusal(JsonElement frame) =>
        frame.TryGetProperty("error", out var e)
            ? Reply.Refused(e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r) ? r.GetString() ?? "error" : "error",
                e.TryGetProperty("message", out var m) ? m.GetString() : null)
            : null;
}
