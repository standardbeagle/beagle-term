using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Detached/backgrounded output buffering for <see cref="ManagedProcess"/> — the <c>process.*</c>
/// id-space.
///
/// The sibling <c>session.*</c> id-space (<c>ManagedSession</c>) was hardened to a byte-capped
/// <see cref="DetachOutputRing"/>; <see cref="ManagedProcess"/> kept the original unbounded
/// <c>List&lt;string&gt;</c>, so a backgrounded or detached process that keeps writing grows the
/// daemon's heap without bound — the exact OOM this app's tmux model invites (detach a chatty
/// process, come back tomorrow). It also cleared the buffer *before* delivery was confirmed, so a
/// replay into a dead client silently dropped the output it was holding.
///
/// Acceptance coverage:
///  - detached output stays inside the byte budget, dropping OLDEST first;
///  - replay after overflow emits an exact truncation marker ahead of the surviving tail;
///  - a failed delivery retains the buffer for the next attach instead of consuming it.
///
/// Deterministic and cross-platform (scripted fake PTY, no shell), so it runs in the fast gate.
/// </summary>
public class ManagedProcessDetachBufferTests
{
    private const long MaxBytes = 4000;
    private const int MaxChunks = 64;
    private const int ChunkBytes = 1000;

    [Fact]
    public async Task DetachedOutput_OverByteBudget_StaysBounded()
    {
        using var h = Harness.Create(MaxBytes, MaxChunks);
        Assert.True(h.Process.Detach());

        // 200 KB pushed at a detached process — 50x the budget.
        for (int i = 0; i < 200; i++)
            h.Pty.Reader.Emit(Payload(i));

        await h.Pty.Reader.WaitDrainedAsync();
        await WaitForStableAsync(() => h.Process.BufferedChunkCount);

        Assert.True(h.Process.BufferedBytes <= MaxBytes,
            $"detach buffer grew to {h.Process.BufferedBytes}B, budget is {MaxBytes}B");
        Assert.True(h.Process.BufferedChunkCount <= MaxChunks);
    }

    /// <summary>
    /// After an overflow, a reattach shows the CURRENT SCREEN — not a truncation marker and the
    /// surviving tail of the transcript.
    ///
    /// <para>
    /// This test previously asserted the opposite, and the change is deliberate. A marker reading
    /// "16000 bytes dropped" describes a gap in a REPLAY; once attach paints from a server-side
    /// emulator there is no gap to describe, because the screen reflects every byte the process
    /// wrote whether or not the ring still holds it. Reporting a loss that did not occur would be
    /// worse than saying nothing.
    /// </para>
    /// <para>
    /// What is still bounded, and still lossy, is SCROLLBACK: the emulator keeps
    /// <c>BEAGLE_SCREEN_SCROLLBACK</c> lines (500 by default), so history beyond that is gone. The
    /// visible screen never is.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ReattachAfterOverflow_PaintsTheCurrentScreen_WithoutATruncationMarker()
    {
        using var h = Harness.Create(MaxBytes, MaxChunks);
        Assert.True(h.Process.Detach());

        // 20 chunks x 1000B into a 4000B budget: the ring drops 16 of them.
        for (int i = 0; i < 20; i++)
            h.Pty.Reader.Emit(Payload(i));

        await h.Pty.Reader.WaitDrainedAsync();
        await WaitForStableAsync(() => h.Process.BufferedChunkCount);

        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await WaitForStableAsync(() => h.Delivered.Count);

        var delivered = h.Delivered;
        Assert.NotEmpty(delivered);
        var painted = string.Concat(delivered);

        // No loss is reported, because none occurred as far as the screen is concerned.
        Assert.DoesNotContain("dropped", painted, StringComparison.Ordinal);

        // The most recent output is on screen even though the ring had evicted most of the
        // stream — the emulator saw every byte.
        Assert.Contains("[0019]", painted, StringComparison.Ordinal);

        // The ring is released once the snapshot lands, so the client is not shown the same
        // output twice (painted screen, then the transcript behind it).
        Assert.Equal(0, h.Process.BufferedChunkCount);
    }

    [Fact]
    public async Task FailedDelivery_RetainsBufferedOutput_ForNextAttach()
    {
        using var h = Harness.Create(MaxBytes, MaxChunks);
        Assert.True(h.Process.Detach());

        for (int i = 0; i < 3; i++)
            h.Pty.Reader.Emit(Payload(i));

        await h.Pty.Reader.WaitDrainedAsync();
        await WaitForStableAsync(() => h.Process.BufferedChunkCount);
        Assert.Equal(3, h.Process.BufferedChunkCount);

        // Reattach onto a dead transport (VPN dropped between attach and first write).
        await h.Client.DisposeAsync();
        Assert.True(await h.Process.AttachAsync(h.Client, cols: null, rows: null));
        await WaitForStableAsync(() => h.Process.BufferedChunkCount);

        // Nothing was delivered, so nothing may be consumed — it replays on the next attach.
        Assert.Equal(3, h.Process.BufferedChunkCount);
    }

    // ---- helpers -----------------------------------------------------------

    private static byte[] Payload(int index) =>
        Encoding.UTF8.GetBytes($"[{index:D4}]".PadRight(ChunkBytes, '.'));

    /// <summary>Polls until <paramref name="sample"/> stops changing across two consecutive reads.</summary>
    private static async Task WaitForStableAsync(Func<int> sample)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        var previous = -1;
        while (Environment.TickCount64 < deadline)
        {
            var current = sample();
            if (current == previous) return;
            previous = current;
            await Task.Delay(50);
        }
    }

    private sealed class Harness : IDisposable
    {
        public required ScriptedPty Pty { get; init; }
        public required ManagedProcess Process { get; init; }
        public required ServerClient Client { get; init; }
        public required MemoryStream Sink { private get; init; }

        /// <summary>Decoded payloads of the <c>process.output</c> notifications written so far.</summary>
        public List<string> Delivered
        {
            get
            {
                var raw = Encoding.UTF8.GetString(Sink.ToArray());
                var result = new List<string>();
                foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    using var doc = JsonDocument.Parse(line);
                    if (!doc.RootElement.TryGetProperty("method", out var m) ||
                        m.GetString() != "process.output")
                        continue;
                    var data = doc.RootElement.GetProperty("params").GetProperty("data").GetString()!;
                    result.Add(Encoding.UTF8.GetString(Convert.FromBase64String(data)));
                }
                return result;
            }
        }

        public static Harness Create(long maxBytes, int maxChunks)
        {
            var pty = new ScriptedPty();
            var model = new ProcessModel
            {
                Id = "proc-detach",
                SessionManagerId = "sm",
                Kind = ProcessKind.Pty,
                Command = "x",
                Name = "x",
                StartedAt = DateTime.UtcNow
            };
            var sink = new MemoryStream();
            var client = new ServerClient(
                new StreamReader(Stream.Null),
                new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });

            var process = new ManagedProcess(model, pty, onExited: null, maxBytes, maxChunks);
            process.AttachAndStartReading(client);

            return new Harness { Pty = pty, Process = process, Client = client, Sink = sink };
        }

        public void Dispose()
        {
            Process.Dispose();
            Sink.Dispose();
        }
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

        /// <summary>Waits until every emitted chunk has been picked up by the read loop.</summary>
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
        public Stream ReaderStream => Reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => Reader.Ended;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose()
        {
            Reader.SignalEof();
            ProcessExited?.Invoke(this, MakeExitArgs(0));
        }

        private static PtyExitedEventArgs MakeExitArgs(int code) =>
            (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { code }, culture: null)!;
    }
}
