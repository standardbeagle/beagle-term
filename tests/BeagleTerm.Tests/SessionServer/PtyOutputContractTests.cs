using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The attach/delivery contract, run against BOTH PTY id-spaces — <c>session.*</c>
/// (<see cref="ManagedSession"/>) and <c>process.*</c> (<see cref="ManagedProcess"/>, screen and
/// pipes) — because the two used to carry hand-copied state machines that drifted: the pipes claim
/// held nothing while the screen claim held everything, only one copy ordered its paint against
/// the drain, only one had forwarding. They now share <see cref="PtyOutputPump"/>, and this is the
/// contract it owes each of them. Deterministic (scripted PTY, no shell), fast gate.
/// </summary>
public sealed class PtyOutputContractTests
{
    public static TheoryData<string> Kinds => new() { "session", "process-screen", "process-pipes" };

    /// <summary>
    /// Reply-gated replay: after a claim, NOTHING reaches the client — not the paint, not the
    /// transcript, not a live chunk that arrives meanwhile — until the caller resumes (having
    /// written its attach reply). Then the client gets everything, each byte once.
    /// </summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Claim_DeliversNothingUntilResume_ThenEverythingOnce(string kind)
    {
        using var ep = Endpoint.Create(kind);
        ep.Pty.Reader.Emit(Bytes("before\n"));
        await ep.Pty.Reader.WaitDrainedAsync();

        var (client, sink) = NewClient();
        Assert.True(ep.Claim(client, takeover: null));

        ep.Pty.Reader.Emit(Bytes("live\n")); // arrives while the attach reply is being written
        await ep.Pty.Reader.WaitDrainedAsync();
        await Task.Delay(150); // let the read loop append it and run its drain

        Assert.Empty(ep.Decode(sink));

        await ep.ResumeAsync();
        await WaitUntilAsync(() => string.Concat(ep.Decode(sink)).Contains("live", StringComparison.Ordinal));

        var delivered = string.Concat(ep.Decode(sink));
        Assert.Equal(1, Count(delivered, "before"));
        Assert.Equal(1, Count(delivered, "live"));
        if (kind == "process-pipes")
            Assert.Equal("before\nlive\n", delivered); // the transcript, verbatim
    }

    /// <summary>
    /// A live holder is displaced only by a claim that NAMES it, and is told so; output then
    /// follows the new holder alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Takeover_OnlyWhenTheHolderIsNamed_AndTheDisplacedSideIsTold(string kind)
    {
        using var ep = Endpoint.Create(kind);
        var (holder, holderSink) = NewClient();
        Assert.True(ep.Claim(holder, takeover: null));
        await ep.ResumeAsync();

        var (intruder, intruderSink) = NewClient();
        Assert.False(ep.Claim(intruder, takeover: null));
        Assert.False(ep.Claim(intruder, takeover: "someone-else"));
        Assert.Equal(holder.Id, ep.AttachedClientId);

        Assert.True(ep.Claim(intruder, takeover: holder.Id));
        await ep.ResumeAsync();
        await WaitUntilAsync(() => Methods(holderSink).Contains(ep.DisplacedMethod));

        var holderOutputBefore = ep.Decode(holderSink).Count;
        ep.Pty.Reader.Emit(Bytes("after\n"));
        await ep.Pty.Reader.WaitDrainedAsync();
        await WaitUntilAsync(() => string.Concat(ep.Decode(intruderSink)).Contains("after", StringComparison.Ordinal));
        Assert.Equal(holderOutputBefore, ep.Decode(holderSink).Count);
    }

    /// <summary>
    /// A dead holder is taken over without being named, and its late disconnect cleanup cannot
    /// tear down the fresh attachment.
    /// </summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task DeadHolder_IsTakenOver_AndItsStaleCleanupDoesNotDetachTheNewOne(string kind)
    {
        using var ep = Endpoint.Create(kind);
        var (old, _) = NewClient();
        Assert.True(ep.Claim(old, takeover: null));
        await ep.ResumeAsync();

        // The old GUI dies; a chunk makes delivery notice and release it.
        await old.DisposeAsync();
        ep.Pty.Reader.Emit(Bytes("into-the-void\n"));
        await ep.Pty.Reader.WaitDrainedAsync();
        await Task.Delay(100);

        var (fresh, freshSink) = NewClient();
        Assert.True(ep.Claim(fresh, takeover: null));
        await ep.ResumeAsync();
        Assert.False(ep.DetachIf(old));

        ep.Pty.Reader.Emit(Bytes("still-flowing\n"));
        await ep.Pty.Reader.WaitDrainedAsync();
        await WaitUntilAsync(() => string.Concat(ep.Decode(freshSink)).Contains("still-flowing", StringComparison.Ordinal));
        // Nothing sent into the dead transport was lost: the fresh holder has it too.
        Assert.Contains("into-the-void", string.Concat(ep.Decode(freshSink)));
    }

    /// <summary>
    /// A holder whose read loop has ended (plain EOF: nothing is faulted yet, and the client is
    /// still registered until its disconnect cleanup finishes) holds nothing. A restore that
    /// arrives in that window used to be refused as held elsewhere and offered a takeover against
    /// a client that would never send another byte.
    /// </summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task AHolderWhoseReadLoopEnded_IsTakenOverWithoutBeingNamed(string kind)
    {
        using var ep = Endpoint.Create(kind);
        var (old, _) = NewClient();
        Assert.True(ep.Claim(old, takeover: null));
        await ep.ResumeAsync();

        old.MarkReadLoopEnded();
        Assert.False(old.IsFaulted, "the window under test is the one before anything faults");

        var (fresh, _) = NewClient();
        Assert.True(ep.Claim(fresh, takeover: null));
        Assert.Equal(fresh.Id, ep.AttachedClientId);
    }

    // --- harness ---------------------------------------------------------------------------

    /// <summary>One id-space behind the four operations the contract is stated in.</summary>
    private sealed class Endpoint : IDisposable
    {
        public required ScriptedPty Pty { get; init; }
        public required string OutputMethod { get; init; }
        public required string DisplacedMethod { get; init; }
        public required Func<ServerClient, string?, bool> ClaimFn { get; init; }
        public required Func<Task> ResumeFn { get; init; }
        public required Func<ServerClient, bool> DetachIfFn { get; init; }
        public required Func<string?> HolderFn { get; init; }
        public required IDisposable Owner { get; init; }

        public bool Claim(ServerClient client, string? takeover) => ClaimFn(client, takeover);
        public Task ResumeAsync() => ResumeFn();
        public bool DetachIf(ServerClient client) => DetachIfFn(client);
        public string? AttachedClientId => HolderFn();

        public List<string> Decode(MemoryStream sink)
        {
            var result = new List<string>();
            foreach (var line in Lines(sink))
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("method", out var m) || m.GetString() != OutputMethod) continue;
                var data = doc.RootElement.GetProperty("params").GetProperty("data").GetString()!;
                result.Add(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
            }
            return result;
        }

        public static Endpoint Create(string kind)
        {
            var pty = new ScriptedPty();
            if (kind == "session")
            {
                var session = new ManagedSession("sess-contract", "x", "x", "/", pty);
                session.StartReading();
                return new Endpoint
                {
                    Pty = pty, OutputMethod = "output", DisplacedMethod = "session.displaced",
                    ClaimFn = (c, t) => session.Attach(c, expectPaint: true, takeover: t),
                    ResumeFn = session.ReplayBufferedOutputAsync,
                    DetachIfFn = c => session.DetachIf(c.Id),
                    HolderFn = () => session.AttachedClientId,
                    Owner = session,
                };
            }

            var model = new ProcessModel
            {
                Id = "proc-contract", SessionManagerId = "sm", Kind = ProcessKind.Pty,
                Command = "x", Name = "x", StartedAt = DateTime.UtcNow
            };
            var process = new ManagedProcess(model, pty, onExited: null, hasScreen: kind == "process-screen");
            process.AttachAndStartReading(null);
            ServerClient? last = null;
            return new Endpoint
            {
                Pty = pty, OutputMethod = "process.output", DisplacedMethod = "process.displaced",
                ClaimFn = (c, t) =>
                {
                    var ok = process.TryClaim(c, cols: null, rows: null, takeover: t);
                    if (ok) last = c;
                    return ok;
                },
                ResumeFn = () => process.ResumeAfterAttachAsync(),
                DetachIfFn = process.DetachIf,
                HolderFn = () => process.AttachedClientId,
                Owner = process,
            };
        }

        public void Dispose() => Owner.Dispose();
    }

    private static (ServerClient Client, MemoryStream Sink) NewClient()
    {
        var sink = new MemoryStream();
        var client = new ServerClient(
            new StreamReader(Stream.Null),
            new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });
        return (client, sink);
    }

    private static IEnumerable<string> Lines(MemoryStream sink) =>
        Encoding.UTF8.GetString(sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static List<string> Methods(MemoryStream sink) =>
        Lines(sink).Select(l =>
        {
            using var doc = JsonDocument.Parse(l);
            return doc.RootElement.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
        }).ToList();

    private static int Count(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("condition not met within the timeout");
    }

    /// <summary>Emits queued chunks from ReadAsync, then blocks until EOF is signaled.</summary>
    private sealed class ScriptedReader : Stream
    {
        private readonly ConcurrentQueue<byte[]> _pending = new();
        private readonly SemaphoreSlim _available = new(0);
        private volatile bool _eof;
        public bool Ended => _eof;

        public void Emit(byte[] data)
        {
            _pending.Enqueue(data);
            _available.Release();
        }

        public void SignalEof()
        {
            _eof = true;
            _available.Release();
        }

        public async Task WaitDrainedAsync()
        {
            var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
            while (!_pending.IsEmpty && Environment.TickCount64 < deadline)
                await Task.Delay(10);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (true)
            {
                await _available.WaitAsync(ct);
                if (_pending.TryDequeue(out var chunk))
                {
                    var n = Math.Min(chunk.Length, buffer.Length);
                    chunk.AsMemory(0, n).CopyTo(buffer);
                    return n;
                }
                if (_eof) return 0;
            }
        }

        public override int Read(byte[] b, int o, int c) =>
            ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private sealed class ScriptedPty : IPtyConnection
    {
        public ScriptedReader Reader { get; } = new();

        public int Pid => 4321;
        public int ExitCode => 0;
        public Stream ReaderStream => Reader;
        public Stream WriterStream { get; } = new MemoryStream();

#pragma warning disable CS0067 // never raised: these processes do not exit during a test
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067

        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int milliseconds) => Reader.Ended;
        public void Dispose() { Reader.SignalEof(); Reader.Dispose(); WriterStream.Dispose(); }
    }
}
